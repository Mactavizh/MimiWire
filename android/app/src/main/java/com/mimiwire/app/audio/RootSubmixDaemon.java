package com.mimiwire.app.audio;

import android.media.AudioFormat;
import android.media.AudioRecord;
import android.os.Looper;

import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.PrintStream;
import java.util.concurrent.atomic.AtomicReference;

/** Loaded by app_process. Only the private stdout pipe carries PCM. */
public final class RootSubmixDaemon {
    private static final int REMOTE_SUBMIX = 8;
    private static final int SAMPLE_RATE = 48_000;
    private static final int CHUNK_SAMPLES = 480 * 2;

    public static void main(String[] args) {
        System.setErr(new PrintStream(new FileOutputStream(FileDescriptor.err), true));
        System.setOut(System.err);
        AtomicReference<AudioRecord> recording = new AtomicReference<>();
        Runtime.getRuntime().addShutdownHook(new Thread(() -> {
            AudioRecord record = recording.getAndSet(null);
            if (record != null) {
                try {
                    if (record.getRecordingState() == AudioRecord.RECORDSTATE_RECORDING) record.stop();
                } finally {
                    record.release();
                }
            }
        }, "mw-submix-release"));

        Thread parent = new Thread(() -> {
            try {
                while (System.in.read() != -1) {
                    // The parent signals shutdown with EOF.
                }
            } catch (IOException ignored) {
                // A broken stdin pipe also means the parent has gone.
            }
            System.exit(0);
        }, "mw-submix-parent");
        parent.setDaemon(true);
        parent.start();

        try (FileOutputStream output = new FileOutputStream(FileDescriptor.out)) {
            if (Looper.myLooper() == null) Looper.prepare();
            int channels = AudioFormat.CHANNEL_IN_STEREO;
            int encoding = AudioFormat.ENCODING_PCM_16BIT;
            int minimumBytes = AudioRecord.getMinBufferSize(SAMPLE_RATE, channels, encoding);
            if (minimumBytes <= 0) {
                throw new IllegalStateException("AudioRecord.getMinBufferSize returned " + minimumBytes);
            }
            // Without an Application, AudioRecord attributes capture to the app_process UID.
            AudioRecord record = new AudioRecord(REMOTE_SUBMIX, SAMPLE_RATE, channels, encoding,
                    Math.max(minimumBytes, CHUNK_SAMPLES * Short.BYTES * 2) * 2);
            recording.set(record);
            if (record.getState() != AudioRecord.STATE_INITIALIZED) {
                throw new IllegalStateException("REMOTE_SUBMIX AudioRecord is uninitialized");
            }
            record.startRecording();
            if (record.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING) {
                throw new IllegalStateException("REMOTE_SUBMIX AudioRecord failed to start");
            }

            output.write(new byte[] {
                    'M', 'W', 'R', 'S', 1, 0, 0, 0, (byte) SAMPLE_RATE, (byte) (SAMPLE_RATE >> 8), 0, 0
            });
            output.flush();
            short[] samples = new short[CHUNK_SAMPLES];
            byte[] pcm = new byte[CHUNK_SAMPLES * Short.BYTES];
            while (true) {
                int filled = 0;
                while (filled < samples.length) {
                    int count = record.read(samples, filled, samples.length - filled, AudioRecord.READ_BLOCKING);
                    if (count <= 0 || count % 2 != 0) {
                        throw new IllegalStateException("Invalid REMOTE_SUBMIX read: " + count);
                    }
                    filled += count;
                }
                for (int i = 0; i < samples.length; ++i) {
                    pcm[2 * i] = (byte) samples[i];
                    pcm[2 * i + 1] = (byte) (samples[i] >> 8);
                }
                output.write(pcm);
                output.flush();
            }
        } catch (IOException ignored) {
            System.exit(0);
        } catch (RuntimeException | LinkageError error) {
            error.printStackTrace(System.err);
            System.exit(1);
        }
    }
}
