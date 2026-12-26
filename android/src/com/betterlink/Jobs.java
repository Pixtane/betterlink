package com.betterlink;

import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.ComponentName;
import android.content.Context;
import android.content.SharedPreferences;
import android.provider.MediaStore;

/** All scheduling goes through the system JobScheduler: the app has no always-running service. */
final class Jobs {
    static final int PERIODIC = 1, MEDIA = 2, NOW = 3;

    static SharedPreferences prefs(Context c) {
        return c.getSharedPreferences("bl", Context.MODE_PRIVATE);
    }

    /** Periodic catch-up on Wi-Fi + an instant trigger when new photos/videos appear. */
    static void scheduleAll(Context c) {
        JobScheduler js = c.getSystemService(JobScheduler.class);
        SharedPreferences p = prefs(c);
        if (p.getString("token", "").isEmpty()) { js.cancel(PERIODIC); js.cancel(MEDIA); return; }
        boolean charging = p.getBoolean("onlyCharging", false);
        ComponentName svc = new ComponentName(c, SyncJob.class);

        JobInfo periodic = new JobInfo.Builder(PERIODIC, svc)
                .setPeriodic(60 * 60 * 1000L, 20 * 60 * 1000L)
                .setRequiredNetworkType(JobInfo.NETWORK_TYPE_UNMETERED)
                .setRequiresCharging(charging)
                .setRequiresBatteryNotLow(true)
                .setPersisted(true)
                .build();
        // Scheduling an id again stops that job if it is running, so leave jobs that are already right alone:
        // otherwise just opening the app would interrupt a backup.
        JobInfo cur = js.getPendingJob(PERIODIC);
        if (cur == null || cur.isRequireCharging() != charging) js.schedule(periodic);
        cur = js.getPendingJob(MEDIA);
        int uris = p.getBoolean("videos", true) ? 2 : 1;
        if (cur == null || cur.isRequireCharging() != charging || cur.getTriggerContentUris() == null || cur.getTriggerContentUris().length != uris)
            scheduleMediaTrigger(c);
    }

    /** Another PC (or this PC with a new identity) doesn't have what the previous one got through the relay. */
    static void forgetRelayProgress(Context c, SharedPreferences.Editor e) {
        //noinspection ResultOfMethodCallIgnored
        new java.io.File(c.getFilesDir(), "relayed.txt").delete();
        e.remove("relayGen").remove("relayCur").remove("relayPart").remove("relayCurAt");
    }

    static void scheduleMediaTrigger(Context c) {
        SharedPreferences p = prefs(c);
        if (p.getString("token", "").isEmpty()) return;
        JobInfo.Builder b = new JobInfo.Builder(MEDIA, new ComponentName(c, SyncJob.class))
                .addTriggerContentUri(new JobInfo.TriggerContentUri(MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                        JobInfo.TriggerContentUri.FLAG_NOTIFY_FOR_DESCENDANTS))
                .setTriggerContentUpdateDelay(30 * 1000L)
                .setTriggerContentMaxDelay(3 * 60 * 1000L)
                .setRequiredNetworkType(JobInfo.NETWORK_TYPE_UNMETERED)
                .setRequiresCharging(p.getBoolean("onlyCharging", false))
                .setRequiresBatteryNotLow(true);
        if (p.getBoolean("videos", true))
            b.addTriggerContentUri(new JobInfo.TriggerContentUri(MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
                    JobInfo.TriggerContentUri.FLAG_NOTIFY_FOR_DESCENDANTS));
        c.getSystemService(JobScheduler.class).schedule(b.build());
    }

    /** Run as soon as possible (Sync now button, or PC asked over USB). No network constraint: USB works via adb reverse. */
    static void now(Context c) {
        // during a pass: one more right after it (scheduling now would only stop a running "now" job)
        if (Syncer.RUNNING.get()) {
            Syncer.AGAIN.set(true);
            if (Syncer.RUNNING.get() || !Syncer.AGAIN.getAndSet(false)) return; // still running, or its end already took the request
        }
        JobInfo j = new JobInfo.Builder(NOW, new ComponentName(c, SyncJob.class))
                .setBackoffCriteria(15 * 1000L, JobInfo.BACKOFF_POLICY_LINEAR)
                .setOverrideDeadline(0)
                .build();
        c.getSystemService(JobScheduler.class).schedule(j);
    }
}
