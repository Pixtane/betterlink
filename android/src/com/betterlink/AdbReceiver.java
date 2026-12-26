package com.betterlink;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;

/** Commands from the PC over USB (adb shell am broadcast). Protected by the DUMP permission: only adb/system can send. */
public class AdbReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context c, Intent i) {
        SharedPreferences p = Jobs.prefs(c);
        if ("com.betterlink.PAIR".equals(i.getAction())) {
            String token = i.getStringExtra("token");
            if (token == null || token.isEmpty()) return;
            String pcId = i.getStringExtra("pcid");
            String fp = i.getStringExtra("fp");
            if (fp == null || fp.isEmpty()) return; // only accept PCs that support encryption
            boolean changed = !token.equals(p.getString("token", "")) || !String.valueOf(pcId).equals(p.getString("pcId", ""))
                    || !fp.equals(p.getString("fp", ""));
            SharedPreferences.Editor e = p.edit()
                    .putString("token", token)
                    .putString("fp", fp.toLowerCase())
                    .putString("pcId", pcId)
                    .putString("pcName", i.getStringExtra("pcname"))
                    .putInt("port", i.getIntExtra("port", Net.DEFAULT_PORT));
            if (changed) {
                e.putBoolean("clean", false).putString("status", "Paired over USB");
                Jobs.forgetRelayProgress(c, e);
            }
            e.apply();
            Jobs.scheduleAll(c);
        } else if ("com.betterlink.SYNC".equals(i.getAction())) {
            p.edit().putBoolean("clean", false).apply(); // PC asked explicitly: do a real check
            Jobs.now(c);
        }
    }
}
