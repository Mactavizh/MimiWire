using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MimiWire.Core.Audio;
using MimiWire.Core.Config;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

internal static partial class Program
{
    private static async Task<int> Main()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "protocol_vectors.json")));
            var vectors = doc.RootElement;
            Equal(2, Int(vectors, "format_version"), "vector format version");
            byte[] keys = CheckHandshake(vectors);
            var frames = Items(vectors, "frames").ToDictionary(item => Str(item, "id"), Wire);
            CheckFrames(vectors, keys, frames);
            CheckReplay(vectors, keys, frames);
            CheckStream(vectors, keys, frames);
            CheckOpus(vectors.GetProperty("opus_interop"));
            CheckHiFiDatagrams();
            CheckRenderAllocation();
            CheckSoftClipAndGain();
            await CheckPresetPriorityAsync();
            await CheckAudioSettingsAndSessionLevelsAsync();
            await CheckSpeakerMuteControllerAsync();
            await CheckFailureRecoveryAsync();
            await CheckTelemetryWriterAsync();
            await CheckStageZeroContractsAsync();
            await CheckHandshakeTelemetryFaultAsync();
            await CheckVirtualCableAsync();
            CheckRndisDetection();
            CheckRndisPresets();
            await CheckRndisPairingAndTelemetryAsync();
            await CheckRndisReconnectAsync();
            await CheckPhoneResponsesAsync();
            CheckBluetoothAddresses();
            CheckBluetoothPresets();
            await CheckBluetoothPairingAndTelemetryAsync();
            await CheckBluetoothStreamAsync();
            await CheckRootCaptureStateAsync();
            await CheckLoopbackAsync();
            await CheckPcMicAndTransportSwitchAsync();
            Console.WriteLine("100% PASS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static byte[] CheckHandshake(JsonElement vectors)
    {
        var fixture = vectors.GetProperty("handshake");
        Equal(2, Int(fixture, "protocol_version"), "handshake protocol version");
        byte[] pcEph = Hex(fixture, "client_eph_pub_hex");
        byte[] phoneEph = Hex(fixture, "server_eph_pub_hex");
        byte[] pcId = Hex(fixture, "client_id_pub_hex");
        byte[] phoneId = Hex(fixture, "server_id_pub_hex");
        var pcParameters = ProtocolCrypto.ImportPoint(pcEph);
        pcParameters.D = Hex(fixture, "client_eph_private_hex");
        var phoneParameters = ProtocolCrypto.ImportPoint(phoneEph);
        phoneParameters.D = Hex(fixture, "server_eph_private_hex");
        using var pc = ECDiffieHellman.Create(pcParameters);
        using var phone = ECDiffieHellman.Create(phoneParameters);
        Bytes(pcEph, ProtocolCrypto.ExportPoint(pc.ExportParameters(false)), "client SEC1 export");
        Bytes(phoneEph, ProtocolCrypto.ExportPoint(phone.ExportParameters(false)), "server SEC1 export");
        byte[] secret = ProtocolCrypto.DeriveSharedSecret(pc, phoneEph);
        Bytes(Hex(fixture, "ecdh_shared_secret_hex"), secret, "raw ECDH secret with leading zero");
        Bytes(secret, ProtocolCrypto.DeriveSharedSecret(phone, pcEph), "reverse ECDH secret");
        Equal(Str(fixture, "qr_fingerprint_b64"), ProtocolCrypto.Fingerprint(pcId), "QR identity fingerprint");
        byte[]? frameKeys = null;
        int modeCount = 0;
        foreach (var mode in Items(fixture, "modes"))
        {
            var pairing = (PairingMode)Int(mode, "pairing_mode");
            var transport = (TransportMode)Int(mode, "transport_mode");
            ushort port = checked((ushort)Int(mode, "server_udp_port"));
            Equal(modeCount++, (int)pairing, "pairing mode");
            byte[] clientNonce = Hex(mode, "client_nonce_hex");
            byte[] serverNonce = Hex(mode, "server_nonce_hex");
            byte[] qr = Hex(mode, "qr_secret_hex");
            byte[] opening = ProtocolCrypto.ClientCommitPreimage(pairing, transport, clientNonce, pcEph, pcId);
            Equal(189, opening.Length, "commitment preimage size");
            byte[] commit = ProtocolCrypto.ClientCommit(pairing, transport, clientNonce, pcEph, pcId);
            Bytes(Hex(mode, "client_commit_hex"), commit, $"{pairing} client commitment");
            byte[] transcript = ProtocolCrypto.Transcript(pairing, transport, port, clientNonce, pcEph, pcId,
                serverNonce, phoneEph, phoneId, qr);
            Equal(pairing == PairingMode.Qr ? 382 : 350, transcript.Length, "transcript size");
            Bytes(Hex(mode, "transcript_hex"), transcript, $"{pairing} transcript");
            byte[] hash = SHA256.HashData(transcript);
            Bytes(Hex(mode, "transcript_hash_hex"), hash, $"{pairing} transcript hash");
            foreach (bool client in new[] { true, false })
            {
                byte[] point = client ? pcId : phoneId;
                byte[] signature = Hex(mode, client ? "client_signature_hex" : "server_signature_hex");
                Check(ProtocolCrypto.Verify(point, client, hash, signature), $"{pairing} fixture signature");
                Check(!ProtocolCrypto.Verify(point, !client, hash, signature), $"{pairing} fixture role reflection");
                using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                point = ProtocolCrypto.ExportPoint(signer.ExportParameters(false));
                signature = ProtocolCrypto.Sign(signer, client, hash);
                Equal(64, signature.Length, "P1363 signature size");
                Check(ProtocolCrypto.Verify(point, client, hash, signature), "generated signature");
                Check(!ProtocolCrypto.Verify(point, !client, hash, signature), "generated role reflection");
            }
            byte[] keys = ProtocolCrypto.KeySchedule(secret, hash);
            Bytes(Hex(mode, "pc_to_phone_key_hex"), keys.AsSpan(0, 32), "PC AES key");
            Bytes(Hex(mode, "pc_to_phone_salt_hex"), keys.AsSpan(32, 4), "PC nonce salt");
            Bytes(Hex(mode, "phone_to_pc_key_hex"), keys.AsSpan(36, 32), "phone AES key");
            Bytes(Hex(mode, "phone_to_pc_salt_hex"), keys.AsSpan(68, 4), "phone nonce salt");
            if (pairing == PairingMode.Sas)
            {
                Bytes(Hex(mode, "sas_digest_hex"), ProtocolCrypto.SasDigest(hash), "SAS digest");
                Equal(Str(mode, "sas_code"), ProtocolCrypto.SasCode(hash), "SAS code");
                Equal(6, ProtocolCrypto.SasCode(hash).Length, "six-digit SAS");
            }
            byte[] lePort = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(lePort, port);
            byte[][] bodies =
            [
                [1, 2, (byte)pairing, (byte)transport, ..commit],
                [2, 0, ..serverNonce, ..phoneEph, ..phoneId, ..lePort],
                [3, ..clientNonce, ..pcEph, ..pcId],
                [4, 0, ..Hex(mode, "server_signature_hex")],
                [5, 0, ..Hex(mode, "client_signature_hex")],
                [6, 0]
            ];
            var framed = Items(mode, "messages_framed_hex").ToArray();
            Equal(6, framed.Length, "handshake message count");
            using var wire = new MemoryStream();
            for (int index = 0; index < bodies.Length; index++)
            {
                long offset = wire.Position;
                HandshakeClient.WriteMessageAsync(wire, bodies[index], CancellationToken.None).GetAwaiter().GetResult();
                Bytes(Convert.FromHexString(framed[index].GetString()!), wire.ToArray().AsSpan((int)offset),
                    $"{pairing} framed handshake message {index + 1}");
            }
            wire.Position = 0;
            foreach (var body in bodies)
                Bytes(body, HandshakeClient.ReadMessageAsync(wire, body.Length, CancellationToken.None)
                    .GetAwaiter().GetResult(), "read one coalesced handshake message");
            Equal(wire.Length, wire.Position, "all framed handshakes consumed");
            if (pairing == PairingMode.Qr)
            {
                Equal(32, qr.Length, "off-wire QR secret size");
                Check(wire.ToArray().AsSpan().IndexOf(qr) < 0, "QR secret appears on wire");
                qr[0] ^= 1;
                byte[] wrongHash = SHA256.HashData(ProtocolCrypto.Transcript(pairing, transport, port,
                    clientNonce, pcEph, pcId, serverNonce, phoneEph, phoneId, qr));
                Check(!ProtocolCrypto.Verify(phoneId, false, wrongHash, Hex(mode, "server_signature_hex")) &&
                    !ProtocolCrypto.Verify(pcId, true, wrongHash, Hex(mode, "client_signature_hex")),
                    "both signatures must bind the off-wire secret");
            }
            if ((int)pairing == Int(vectors, "frame_pairing_mode"))
                frameKeys = keys;
        }
        var mismatch = fixture.GetProperty("commit_mismatch");
        int badMode = Int(mismatch, "pairing_mode");
        var original = Items(fixture, "modes").Single(mode => Int(mode, "pairing_mode") == badMode);
        byte[] badReveal = Hex(mismatch, "reveal_framed_hex");
        Equal((ushort)163, BinaryPrimitives.ReadUInt16LittleEndian(badReveal), "altered reveal length");
        Equal((byte)3, badReveal[2], "altered reveal type");
        byte[] badCommit = ProtocolCrypto.ClientCommit((PairingMode)badMode, (TransportMode)Int(original, "transport_mode"),
            badReveal.AsSpan(3, 32), badReveal.AsSpan(35, 65), badReveal.AsSpan(100, 65));
        Check(!CryptographicOperations.FixedTimeEquals(Hex(original, "client_commit_hex"), badCommit),
            "altered opening must fail the commitment");
        Bytes([2, 0, 4, 5], Hex(mismatch, "response_framed_hex"), "ERR_COMMIT response");
        Equal(3, modeCount, "pairing fixture count");
        Console.WriteLine("PASS 3 handshake v2 modes, 189-byte commitment, 18 messages, commit mismatch, QR binding, ECDH, HKDF and SAS");
        return frameKeys ?? throw new InvalidDataException("Missing frame key schedule.");
    }

    private static unsafe void CheckFrames(JsonElement v, byte[] keys, Dictionary<string, byte[]> frames)
    {
        Equal(16, Marshal.SizeOf<MwFrameHeader>(), "frame ABI size");
        Equal(20, Marshal.SizeOf<MwEncoderConfig>(), "encoder config ABI size");
        Equal(16, Marshal.SizeOf<MwReceiverConfig>(), "receiver config ABI size");
        Equal(88, Marshal.SizeOf<MwReceiverStats>(), "receiver stats ABI size");
        Equal(14, frames.Count, "authenticated frame fixture count");
        Span<byte> headerBytes = stackalloc byte[16];
        Span<byte> nonce = stackalloc byte[12];
        var used = new HashSet<string>();
        var fixtures = Items(v, "frames").ToDictionary(item => Str(item, "id"));
        foreach ((string name, var entry) in fixtures)
        {
            var fields = entry.GetProperty("fields");
            var link = Link(entry);
            var direction = (WireDirection)Int(entry, "direction");
            var header = new MwFrameHeader((byte)Int(fields, "ver_type"), (byte)Int(fields, "flags"),
                (byte)Int(fields, "stream_id"), (byte)Int(fields, "cfg_epoch"), UInt(fields, "seq"),
                UInt(fields, "ts_samples"), (ushort)Int(fields, "payload_len"), (ushort)Int(fields, "aux"));
            var wire = frames[name];
            Bytes(Hex(entry, "header_hex"), wire.AsSpan(0, 16), $"{name} header fixture");
            FrameCodec.WriteHeader(headerBytes, header);
            Bytes(wire.AsSpan(0, 16), headerBytes, $"{name} header encode");
            Equal(header, FrameCodec.ReadHeader(wire), $"{name} header decode");
            fixed (byte* bytes = headerBytes)
            {
                Equal(MwStatus.Ok, CoreNative.HeaderEncode(header, bytes), $"{name} native header encode");
                Bytes(wire.AsSpan(0, 16), headerBytes, $"{name} native header bytes");
                Equal(MwStatus.Ok, CoreNative.HeaderDecode(bytes, out var native), $"{name} native header decode");
                Equal(header, native, $"{name} native fields");
            }
            ushort epoch = (ushort)Int(entry, "seq_wrap_epoch");
            long ext = ((long)epoch << 32) | header.Seq;
            ProtocolCrypto.WriteNonce(nonce, keys.AsSpan(32 + 36 * (int)direction, 4), direction, header.StreamId,
                header.CfgEpoch, epoch, header.Seq);
            Bytes(Hex(entry, "nonce_hex"), nonce, $"{name} nonce");
            Check(used.Add($"{direction}:{Convert.ToHexString(nonce)}"), $"{name} duplicate nonce");
            using var tx = new FrameCodec(keys, direction);
            Bytes(wire, tx.Seal(header, Hex(entry, "plaintext_hex"), link, ext), $"{name} ciphertext/tag");
            using var rx = new FrameCodec(keys, Flip(direction));
            if (epoch != 0)
                rx.SeedReplay(header.StreamId, ext - 1, 1);
            Equal(FrameResult.Accept, rx.Open(wire, link, out var frame), $"{name} authenticated decode");
            Equal(header, frame!.Header, $"{name} decoded header");
            Bytes(Hex(entry, "plaintext_hex"), frame.Payload, $"{name} decoded payload");
        }

        int nonceCount = 0;
        foreach (var item in Items(v, "nonce_cases"))
        {
            nonceCount++;
            var direction = (WireDirection)Int(item, "direction");
            ProtocolCrypto.WriteNonce(nonce, keys.AsSpan(32 + 36 * (int)direction, 4), direction,
                (byte)Int(item, "stream_id"), (byte)Int(item, "cfg_epoch"),
                (ushort)Int(item, "seq_wrap_epoch"), UInt(item, "seq"));
            Bytes(Hex(item, "nonce_hex"), nonce, $"explicit nonce {nonceCount}");
        }
        Equal(7, nonceCount, "nonce fixture count");
        var invalid = Items(v, "invalid_media");
        Equal(23, invalid.Length, "invalid media fixture count");
        foreach (var item in invalid)
        {
            var h = FrameCodec.ReadHeader(Hex(item, "header_hex"));
            var direction = (WireDirection)(item.TryGetProperty("direction", out var d) ? d.GetInt32() : h.StreamId % 2);
            Equal(Str(item, "reason"), FrameCodec.Validate(h, Hex(item, "plaintext_hex"), Link(item), direction),
                Str(item, "id"));
        }
        var datagrams = Items(v, "datagrams");
        Equal(3, datagrams.Length, "bad datagram fixture count");
        using (var rx = new FrameCodec(keys, WireDirection.PhoneToPc))
            foreach (var item in datagrams)
            {
                Equal("bad_size", Str(item, "result"), Str(item, "id"));
                Equal(FrameResult.BadSize, rx.Open(Hex(item, "wire_hex"), FrameLink.Datagram, out _), Str(item, "id"));
            }
        var tamper = Items(v, "tamper");
        Equal(3, tamper.Length, "tamper fixture count");
        foreach (var item in tamper)
        {
            var source = fixtures[Str(item, "frame_id")];
            string field = Str(item, "replace");
            byte[] Modified(string key) => key == field ? Hex(item, "value_hex") : Hex(source, key);
            byte[] changed = [.. Modified("header_hex"), .. Modified("ciphertext_hex"), .. Modified("tag_hex")];
            using var rx = new FrameCodec(keys, Flip((WireDirection)Int(source, "direction")));
            Equal("auth_failure", Str(item, "result"), field);
            Equal(FrameResult.BadTag, rx.Open(changed, Link(source), out _), field);
            Equal(1L, rx.AuthFailures, "bad tag counter");
            Equal(FrameResult.Accept, rx.Open(frames[Str(item, "frame_id")], Link(source), out _), "tamper did not-advance replay");
        }
        CheckPayloadFixtures(fixtures);
        Console.WriteLine("PASS 14 authenticated frames, 7 nonces, 23 invalid media, 3 malformed datagrams and 3 tamper vectors");
    }

    private static void CheckPayloadFixtures(Dictionary<string, JsonElement> frames)
    {
        foreach (string[] history in new[] { new[] { "red_one", "opus" }, new[] { "red_two", "red_one", "opus" } })
        {
            var current = frames[history[0]];
            var h = FrameCodec.ReadHeader(Hex(current, "header_hex"));
            var payload = Hex(current, "plaintext_hex").AsSpan();
            int offset = h.Aux;
            Equal(history.Length - 1, (int)payload[offset++], "RED depth");
            for (int i = 1; i < history.Length; i++)
            {
                var earlier = frames[history[i]];
                var earlierHeader = FrameCodec.ReadHeader(Hex(earlier, "header_hex"));
                byte[] earlierPayload = Hex(earlier, "plaintext_hex");
                Equal(unchecked(h.Seq - (uint)i), earlierHeader.Seq, "RED predecessor sequence");
                int length = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
                offset += 2;
                int primary = earlierHeader.Aux == 0 ? earlierPayload.Length : earlierHeader.Aux;
                Bytes(earlierPayload.AsSpan(0, primary), payload.Slice(offset, length), "RED predecessor primary");
                offset += length;
            }
            Equal(payload.Length, offset, "end of RED envelope");
        }
        var pcm = Hex(frames["pcm_5ms"], "plaintext_hex");
        for (int i = 0; i < 240; i++)
        {
            Equal(-32768 + 53 * i, (int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * i)), "PCM left");
            Equal(32767 - 53 * i, (int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(4 * i + 2)), "PCM right");
        }
        byte[] ping = Hex(frames["ping"], "plaintext_hex");
        byte[] pong = Hex(frames["pong"], "plaintext_hex");
        Equal(0x0102030405060708UL, BinaryPrimitives.ReadUInt64LittleEndian(ping), "ping timestamp");
        Bytes(ping, pong.AsSpan(0, 8), "pong echo");
        Equal(0x1122334455667788UL, BinaryPrimitives.ReadUInt64LittleEndian(pong.AsSpan(8)), "pong peer timestamp");
    }

    private static void CheckReplay(JsonElement v, byte[] keys, Dictionary<string, byte[]> frames)
    {
        var replay = v.GetProperty("replay");
        byte stream = (byte)Int(replay, "stream_id");
        using var rx = new FrameCodec(keys, Flip((WireDirection)Int(replay, "direction")));
        rx.SeedReplay(stream, replay.GetProperty("initial_high").GetInt64(),
            ulong.Parse(Str(replay, "initial_bitmap_hex"), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        var steps = Items(replay, "steps");
        Equal(9, steps.Length, "replay fixture count");
        foreach (var step in steps)
        {
            string id = Str(step, "frame_id");
            var wire = frames[id].ToArray();
            if (step.TryGetProperty("flip_tag_bit", out var flip) && flip.GetBoolean())
                wire[^1] ^= 1;
            Equal(stream, FrameCodec.ReadHeader(wire).StreamId, $"{id} replay stream");
            FrameResult status = rx.Open(wire, FrameLink.Datagram, out _);
            Equal(Str(step, "result"), status == FrameResult.BadTag ? "bad_tag" : status.ToString().ToLowerInvariant(), id);
        }
        Equal(1L, rx.AuthFailures, "replay auth failures");
        Equal(3L, rx.ReplaysDropped, "replay drops");
        var window = new ReplayWindow { High = 0, Bitmap = 1 };
        Equal(FrameResult.Old, window.Preview(0x80000000, out _), "ambiguous sequence half range");
        window.High = ReplayWindow.MaxSequence;
        Equal(FrameResult.Old, window.Preview(0, out _), "exhausted 48-bit sequence");
        Console.WriteLine("PASS 9 replay steps, wraparound, old/duplicate rejection and failed tag rollback");
    }

    private static void CheckStream(JsonElement v, byte[] keys, Dictionary<string, byte[]> frames)
    {
        var cases = Items(v, "stream_framing");
        Equal(9, cases.Length, "stream fixture count");
        foreach (var item in cases)
        {
            string id = Str(item, "id");
            var reader = new StreamFrameReader();
            string result = "ok";
            bool literal = item.TryGetProperty("emitted_hex_by_chunk", out var expected);
            if (!literal)
                expected = item.GetProperty("emitted_ids_by_chunk");
            int index = 0;
            foreach (var chunk in Items(item, "chunks_hex"))
            {
                var emitted = new List<byte[]>();
                try { reader.Feed(Convert.FromHexString(chunk.GetString()!), emitted.Add); }
                catch (InvalidDataException ex) { result = ex.Message; }
                var byChunk = expected[index++].EnumerateArray().ToArray();
                Equal(byChunk.Length, emitted.Count, $"{id} frames emitted per chunk");
                for (int i = 0; i < emitted.Count; i++)
                {
                    string expectedValue = byChunk[i].GetString()!;
                    Bytes(literal ? Convert.FromHexString(expectedValue) : frames[expectedValue], emitted[i], $"{id} emitted bytes");
                    if (literal)
                    {
                        var spec = item.GetProperty("empty_payload_validation");
                        var direction = (WireDirection)Int(spec, "direction");
                        var header = FrameCodec.ReadHeader(emitted[i]);
                        using var rx = new FrameCodec(keys, Flip(direction));
                        Equal(0, Int(spec, "seq_wrap_epoch"), "minimum frame wrap epoch");
                        Equal(FrameResult.InvalidFrame, rx.Open(emitted[i], FrameLink.Stream, out _), "minimum frame authenticated rejection");
                        Equal(Str(spec, "result"), FrameCodec.Validate(header, [], FrameLink.Stream, direction),
                            "minimum frame payload rejection reason");
                    }
                }
                if (result != "ok")
                    break;
            }
            Equal(expected.GetArrayLength(), index, $"{id} inspected chunks");
            if (result == "ok")
            {
                try { reader.Complete(); }
                catch (InvalidDataException ex) { result = ex.Message; }
            }
            Equal(Str(item, "result"), result, id);
        }
        Console.WriteLine("PASS 9 stream framing cases");
    }

    private static void CheckOpus(JsonElement opus)
    {
        int rate = Int(opus, "sample_rate");
        int frames = Int(opus, "frame_samples");
        int channels = Int(opus, "channels");
        Equal(48000, rate, "Opus sample rate");
        Equal(480, frames, "Opus fixture frame size");
        Equal(2, channels, "Opus fixture channels");
        var packets = Items(opus, "packets_hex").Select(p => Convert.FromHexString(p.GetString()!)).ToArray();
        Equal(18, packets.Length, "Opus fixture count");
        using var rx = new CoreReceiver(new MwReceiverConfig(30, 20, 60, 0, 0, 0));
        var output = new float[packets.Length * frames * channels];
        for (int i = 0; i < packets.Length + 3; i++)
        {
            ulong now = (ulong)(i * 10_000);
            if (i < packets.Length)
            {
                var payload = packets[i];
                var header = new MwFrameHeader(0x11, (byte)(i == packets.Length - 1 ? 8 : 0), 2, 1,
                    (uint)i, (uint)(i * frames), (ushort)payload.Length, 0);
                Equal(MwStatus.Ok, rx.Push(header, payload, now), $"native Opus packet {i}");
            }
            Equal(MwStatus.Ok, rx.Process(now), $"native Opus process {i}");
            if (i >= 3)
                Equal(MwStatus.Ok, rx.Pull(output.AsSpan((i - 3) * frames * channels, frames * channels),
                    (ulong)((i - 3) * frames), now), $"native Opus pull {i}");
        }
        var stats = rx.GetStats();
        Equal((ulong)packets.Length, stats.RxPackets, "native Opus packet count");
        Equal(0UL, stats.RxLostPackets + stats.Underruns + stats.PlcFrames, "golden Opus clean playout");
        Equal(1d, stats.ResampleRatio, "golden Opus ratio");
        // The native ABI includes the Speex quality-4 filter, which adds 32 samples at unity.
        int delay = Int(opus, "lookahead_samples") + 32;
        int scoreStart = Int(opus, "score_start_sample");
        double[] scores = new double[channels];
        var tones = Items(opus, "tones_hz_amplitude");
        for (int channel = 0; channel < channels; channel++)
        {
            var components = tones[channel].EnumerateArray().Select(pair => (Hz: pair[0].GetDouble(),
                Amplitude: pair[1].GetDouble())).ToArray();
            double signal = 0, error = 0;
            for (int i = scoreStart; i < output.Length / channels - delay; i++)
            {
                double expected = 0;
                foreach (var tone in components)
                    expected += tone.Amplitude * Math.Sin(2 * Math.PI * tone.Hz * i / rate);
                double delta = output[(i + delay) * channels + channel] - expected;
                signal += expected * expected;
                error += delta * delta;
            }
            scores[channel] = 10 * Math.Log10(signal / error);
            Check(scores[channel] >= Math.Max(25, Int(opus, "min_snr_db")), $"Opus SNR channel {channel}: {scores[channel]:F2} dB");
        }
        Console.WriteLine($"PASS 18 native Opus packets, SNR {scores[0]:F2} dB L / {scores[1]:F2} dB R");
    }

    private static void CheckHiFiDatagrams()
    {
        var profile = AudioPresets.Resolve(new AudioSettings { ActivePreset = "hi_fi" }, TransportKind.LanUdp);
        Equal(new AudioStreamConfig("opus", 20, 320, 1, "audio"), profile, "LAN hi_fi preset");
        using var encoder = new CoreEncoder(profile.ToEncoder());
        using var receiver = new CoreReceiver(new MwReceiverConfig(40, 20, 120, 0, 0, 1));
        var payload = new byte[FrameCodec.Budget(FrameLink.Datagram)];
        Equal(1200, payload.Length, "UDP payload budget");
        const int frames = 960, packets = 25;
        var pcm = new float[frames * 2];
        var output = new float[pcm.Length];
        for (int i = 0; i < packets + 2; ++i)
        {
            ulong now = (ulong)i * 20_000;
            if (i < packets)
            {
                for (int j = 0; j < frames; ++j)
                {
                    double phase = 2 * Math.PI * 440 * (i * frames + j) / 48_000;
                    pcm[2 * j] = (float)(0.4 * Math.Sin(phase));
                    pcm[2 * j + 1] = (float)(0.4 * Math.Sin(phase + 0.4));
                }
                Equal(MwStatus.Ok, encoder.Encode(pcm, (ulong)i * frames, (uint)i, payload, out var header),
                    $"hi_fi UDP encode {i}");
                Check(header.PayloadLen > 0 && header.PayloadLen <= payload.Length, $"hi_fi UDP size {i}");
                if (i == packets - 1) header.Flags |= 8; // EOS
                Equal(MwStatus.Ok, receiver.Push(header, payload.AsSpan(0, header.PayloadLen), now),
                    $"hi_fi UDP push {i}");
            }
            Equal(MwStatus.Ok, receiver.Process(now), $"hi_fi process {i}");
            if (i < 2) continue;
            Equal(MwStatus.Ok, receiver.Pull(output, (ulong)(i - 2) * frames, now), $"hi_fi pull {i}");
            Check(output.All(float.IsFinite) && output.Average(x => x * x) > 0.01f, $"hi_fi PCM {i}");
        }
        var stats = receiver.GetStats();
        Equal((ulong)packets, stats.RxPackets, "hi_fi received packets");
        Equal(0UL, stats.RxLostPackets + stats.RxLatePackets + stats.PlcFrames + stats.Underruns +
            stats.Overruns + stats.RedRecovered, "hi_fi clean playout");
        Console.WriteLine($"PASS hi_fi 20 ms 320 kbps UDP: {packets} packets, 0 drops");
    }

    private static void CheckRenderAllocation()
    {
        using var rx = new CoreReceiver(MwReceiverConfig.Balanced);
        var pump = new AudioOutputPump(rx) { Active = true };
        var block = new float[960];
        for (ulong i = 0; i < 2048; i++)
            pump.Fill(block, i * 480, i * 10_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong i = 2048; i < 6144; i++)
            pump.Fill(block, i * 480, i * 10_000);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Equal(0L, bytes, "steady state WASAPI PCM pump allocation");
        rx.Dispose();
        Array.Fill(block, 1f);
        pump.Fill(block, 0, 0);
        Check(block.All(sample => sample == 0), "late pump after disposal emits silence");
        Console.WriteLine("PASS WASAPI PCM pump 0 GC bytes over 4096 pulls and safe late pull");
    }

    private static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidDataException(detail);
    }

    private static void Equal<T>(T expected, T actual, string detail) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"{detail}: expected {expected}, got {actual}");

    private static void Bytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string detail) =>
        Check(expected.SequenceEqual(actual), $"{detail}: byte mismatch ({expected.Length}/{actual.Length})");

    private static JsonElement[] Items(JsonElement obj, string field) => obj.GetProperty(field).EnumerateArray().ToArray();
    private static string Str(JsonElement obj, string field) => obj.GetProperty(field).GetString()!;
    private static byte[] Hex(JsonElement obj, string field) => Convert.FromHexString(Str(obj, field));
    private static int Int(JsonElement obj, string field) => obj.GetProperty(field).GetInt32();
    private static uint UInt(JsonElement obj, string field) => obj.GetProperty(field).GetUInt32();
    private static FrameLink Link(JsonElement obj) => Str(obj, "link") == "udp" ? FrameLink.Datagram : FrameLink.Stream;
    private static WireDirection Flip(WireDirection direction) => (WireDirection)(1 - (int)direction);
    private static byte[] Wire(JsonElement obj) => [.. Hex(obj, "header_hex"), .. Hex(obj, "ciphertext_hex"), .. Hex(obj, "tag_hex")];
}
