package com.betterlink;

import android.app.job.JobParameters;
import android.app.job.JobService;

/** Runs a sync pass on a background thread when the system decides conditions are right. */
public class SyncJob extends JobService {
    private Syncer syncer;
    private Thread thread;

    @Override
    public boolean onStartJob(final JobParameters params) {
        if (params.getJobId() == Jobs.MEDIA) Jobs.scheduleMediaTrigger(this); // content triggers are one-shot
        if (!Syncer.RUNNING.compareAndSet(false, true)) return false; // another pass is already running
        syncer = new Syncer(this);
        thread = new Thread(() -> {
            boolean retry = false;
            try {
                retry = syncer.run() == Syncer.Result.RETRY_LATER;
            } catch (Throwable t) {
                Jobs.prefs(this).edit().putString("status", "Error: " + t.getMessage()).apply();
            } finally {
                Syncer.RUNNING.set(false);
            }
            // periodic jobs can't be "rescheduled"; queue a one-off continuation instead
            if (retry && params.getJobId() != Jobs.NOW) Jobs.now(this);
            jobFinished(params, retry && params.getJobId() == Jobs.NOW);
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
