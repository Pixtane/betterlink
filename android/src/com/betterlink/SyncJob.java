package com.betterlink;

import android.app.job.JobParameters;
import android.app.job.JobService;

/** Runs a sync pass on a background thread when the system decides conditions are right. */
public class SyncJob extends JobService {
    private Syncer syncer;
    private Thread thread;

    @Override
    public boolean onStartJob(final JobParameters params) {
        final boolean media = params.getJobId() == Jobs.MEDIA;
        if (!Syncer.RUNNING.compareAndSet(false, true)) { // another pass is already running: have it followed by a new one
            Syncer.AGAIN.set(true);
            if (media) Jobs.scheduleMediaTrigger(this);
            return false;
        }
        syncer = new Syncer(this);
        thread = new Thread(() -> {
            boolean retry = false;
            try {
                retry = syncer.run() == Syncer.Result.RETRY_LATER;
            } catch (Throwable t) {
                Jobs.prefs(this).edit().putString("status", "Error: " + (t.getMessage() == null ? t.getClass().getSimpleName() : t.getMessage())).apply();
            } finally {
                syncer.cancelNotification();
                Syncer.RUNNING.set(false);
            }
            boolean again = Syncer.AGAIN.getAndSet(false);
            // periodic jobs can't be "rescheduled"; queue a one-off continuation instead
            if ((retry || again) && params.getJobId() != Jobs.NOW) Jobs.now(this);
            // content triggers are one-shot. Only now: scheduling the same id at the start would stop this very job
            if (media) Jobs.scheduleMediaTrigger(this);
            jobFinished(params, retry && !again && params.getJobId() == Jobs.NOW);
            if (again && params.getJobId() == Jobs.NOW) Jobs.now(this);
        }, "sync");
        thread.start();
        return true;
    }

    @Override
    public boolean onStopJob(JobParameters params) {
        // time limit or constraints lost: stop cleanly, partial upload is kept by the PC and resumed later
        if (syncer != null) syncer.stop();
        return true;
    }
}
