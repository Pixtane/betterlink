package com.betterlink;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/** Content-trigger jobs don't survive reboot/updates; re-register them. */
public class BootReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context c, Intent i) {
        Jobs.scheduleAll(c);
    }
}
