package com.mimiwire.spike;

import android.media.AudioFormat;
import android.media.AudioRecord;
import android.os.Looper;
import android.os.Process;
import android.os.SystemClock;
import org.json.JSONObject;

/** Runs from app_process without a bound Application or any Compose/Kotlin dependencies. */
public final class RootSubmixProbe {
    private static final int REMOTE_SUBMIX = 8;
    private static final int SAMPLE_RATE = 48_000;

    public static void main(String[] args) throws Exception {
        int seconds = 10;
        boolean opened = false;
        boolean started = false;
        long framesRead = 0;
        long nonZeroFrames = 0;
        double squares = 0;
        Throwable failure = null;
        AudioRecord record = null;
        try {
            if (args.length != 0) {
                if (args.length != 2 || !"--seconds".equals(args[0])) {
                    throw new IllegalArgumentException("Expected --seconds N");
                }
                seconds = Integer.parseInt(args[1]);
            }
            if (seconds < 1 || seconds > 300) {
                throw new IllegalArgumentException("--seconds must be 1–300");
            }
            if (Looper.myLooper() == null) {
                Looper.prepare();
            }
            int channels = AudioFormat.CHANNEL_IN_STEREO;
            int encoding = AudioFormat.ENCODING_PCM_16BIT;
            int minimumBytes = AudioRecord.getMinBufferSize(SAMPLE_RATE, channels, encoding);
            if (minimumBytes <= 0) {
                throw new IllegalStateException("getMinBufferSize returned " + minimumBytes);
            }
            // With no Application, AOSP AudioRecord uses the process UID's command-line attribution.
            record = new AudioRecord(REMOTE_SUBMIX, SAMPLE_RATE, channels, encoding,
                    Math.max(minimumBytes, 3_840) * 2);
            opened = record.getState() == AudioRecord.STATE_INITIALIZED;
            if (!opened) {
                throw new IllegalStateException("REMOTE_SUBMIX AudioRecord is uninitialized");
            }
            record.startRecording();
            started = record.getRecordingState() == AudioRecord.RECORDSTATE_RECORDING;
            if (!started) {
                throw new IllegalStateException("REMOTE_SUBMIX did not enter RECORDSTATE_RECORDING");
            }

            short[] samples = new short[1_920];
            long end = SystemClock.elapsedRealtime() + seconds * 1_000L;
            while (SystemClock.elapsedRealtime() < end) {
                int count = record.read(samples, 0, samples.length, AudioRecord.READ_NON_BLOCKING);
                if (count < 0) {
                    throw new IllegalStateException("AudioRecord.read returned " + count);
                }
                if (count == 0) {
                    SystemClock.sleep(5);
                    continue;
                }
                if ((count & 1) != 0) {
                    throw new IllegalStateException("AudioRecord returned an incomplete stereo frame");
                }
                for (int i = 0; i < count; i += 2) {
                    double left = samples[i] / 32768.0;
                    double right = samples[i + 1] / 32768.0;
                    squares += left * left + right * right;
                    if (samples[i] != 0 || samples[i + 1] != 0) {
                        nonZeroFrames++;
                    }
                }
                framesRead += count / 2;
            }
        } catch (Exception | LinkageError error) {
            failure = error;
        } finally {
            if (record != null) {
                try {
                    record.release();
                } catch (RuntimeException releaseError) {
                    if (failure == null) {
                        failure = releaseError;
                    }
                }
            }
        }

        JSONObject result = new JSONObject()
                .put("uid", Process.myUid())
                .put("seconds", seconds)
                .put("opened", opened)
                .put("started", started)
                .put("framesRead", framesRead)
                .put("nonZeroFrames", nonZeroFrames)
                .put("rmsDbfs", squares > 0 ? 10 * Math.log10(squares / (2 * framesRead)) : JSONObject.NULL)
                .put("exception", failure == null ? JSONObject.NULL : failure.getClass().getName())
                .put("message", failure == null || failure.getMessage() == null ? JSONObject.NULL : failure.getMessage());
        System.out.println(result);
        System.exit(failure == null ? 0 : 1);
    }
}
