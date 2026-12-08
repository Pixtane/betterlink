package com.betterlink;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;

import java.util.Arrays;
import java.util.HashSet;
import java.util.Set;

/**
 * Large files (over the user's limit) are only sent over the internet relay after the user approves them.
 * One notification with "Send now"; the same action is in the app. Approval covers the files waiting right now.
 */
public final class Approvals extends BroadcastReceiver {
    static final String ACTION = "com.betterlink.APPROVE";
    private static final int NOTIF_ID = 8;

    static void update(Context c, int count, long bytes, long limit) {
        NotificationManager nm = c.getSystemService(NotificationManager.class);
        SharedPreferences sp = Jobs.prefs(c);
        if (count == 0) {
            nm.cancel(NOTIF_ID);
            sp.edit().remove("heldNotified").apply();
            return;
        }
        String sig = count + ":" + bytes;
        if (sig.equals(sp.getString("heldNotified", ""))) return; // don't nag about the same files every hour
        sp.edit().putString("heldNotified", sig).apply();
        if (nm.getNotificationChannel("approve") == null)
            nm.createNotificationChannel(new NotificationChannel("approve", "Large files waiting", NotificationManager.IMPORTANCE_DEFAULT));
        PendingIntent open = PendingIntent.getActivity(c, 0, new Intent(c, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent send = PendingIntent.getBroadcast(c, 1, new Intent(ACTION).setClass(c, Approvals.class), PendingIntent.FLAG_IMMUTABLE);
        String text = count + (count == 1 ? " file" : " files") + " (" + Relay.size(bytes) + ") over " + Relay.size(limit)
                + " — send over the internet, or wait until you're home.";
        Notification n = new Notification.Builder(c, "approve")
                .setSmallIcon(R.drawable.ic_notif)
                .setContentTitle("Large files waiting for your OK")
                .setContentText(text)
                .setStyle(new Notification.BigTextStyle().bigText(text))
                .setContentIntent(open)
                .setAutoCancel(true)
                .addAction(new Notification.Action.Builder(null, "Send now", send).build())
                .build();
        try { nm.notify(NOTIF_ID, n); } catch (SecurityException ignored) { }
    }

    /** Approve everything currently waiting and start sending. */
    static void approveAll(Context c) {
        SharedPreferences sp = Jobs.prefs(c);
        String held = sp.getString("held", "");
        if (held.isEmpty()) return;
        Set<String> approved = new HashSet<>(sp.getStringSet("approved", new HashSet<String>()));
        approved.addAll(Arrays.asList(held.split(",")));
        sp.edit().putStringSet("approved", approved).remove("held").remove("heldBytes")
                .remove("relayGen") // force a fresh pass instead of the "nothing changed" shortcut
                .apply();
        c.getSystemService(NotificationManager.class).cancel(NOTIF_ID);
        Jobs.now(c);
    }

    @Override
    public void onReceive(Context c, Intent i) {
        if (ACTION.equals(i.getAction())) approveAll(c);
    }
}
