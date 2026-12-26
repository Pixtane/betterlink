package com.betterlink;

import android.Manifest;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.ContentUris;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.MediaStore;

import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * One sync pass. Reads the MediaStore index (no file walking, no copies inside the app),
 * asks the PC which files it is missing, then streams only those, resuming partial uploads.
 */
final class Syncer {
    static final AtomicBoolean RUNNING = new AtomicBoolean();
    /** Asked for while a pass was running: do one more when it ends. */
    static final AtomicBoolean AGAIN = new AtomicBoolean();
    private static final int NOTIF_ID = 7;

    enum Result { DONE, RETRY_LATER }

    private final Context ctx;
    private final SharedPreferences sp;
    private volatile boolean stopped;
    private volatile HttpURLConnection current;

    Syncer(Context c) { ctx = c.getApplicationContext(); sp = Jobs.prefs(ctx); }

    void stop() {
        stopped = true;
        HttpURLConnection c = current;
        if (c != null) c.disconnect();
    }

    static final class Item {
        Uri uri; long key; String bucket, name; long size, mtime; long offset;
    }

    private void status(String s) {
        sp.edit().putString("status", s).putLong("statusAt", System.currentTimeMillis()).apply();
    }

    Result run() {
        String token = sp.getString("token", "");
        if (token.isEmpty()) { status("Not paired with a PC yet"); return Result.DONE; }
        if (sp.getString("fp", "").isEmpty()) { status("Pair again to enable encryption"); return Result.DONE; }
        if (!hasMediaPermission(ctx)) { status("Needs photo & video access"); return Result.DONE; }

        status("Looking for your PC…");
        String[] hello = new String[1];
        Net.Pc pc = Net.findPaired(ctx, hello);
        if (pc == null) {
            Relay relay = Relay.from(sp);
            if (relay != null && Relay.onWifi(ctx)) return runRelay(relay);
            status(relay != null ? "PC not reachable — internet backup runs on Wi-Fi only" : "PC not reachable — will retry on Wi-Fi/USB");
            return Result.DONE;
        }
        if ("401".equals(hello[0])) { status("PC doesn't recognise this phone — pair again"); return Result.DONE; }
        String[] h = hello[0].split("\n", -1);
        Relay.save(sp, h);
        sp.edit().putInt("pcShares", h.length > 12 && !h[12].trim().isEmpty() ? Integer.parseInt(h[12].trim()) : 0).apply();
        String pcName = h.length > 2 ? h[2] : "PC";
        boolean accepting = h.length > 3 && h[3].equals("1");
        String via = pc.host.equals("127.0.0.1") ? "USB" : "Wi-Fi";
        sp.edit().putString("pcName", pcName).putString("via", via).apply();
        if (!accepting) {
            String why = h.length > 4 && !h[4].isEmpty() ? h[4] : "paused";
            status(pcName + ": " + why);
            return Result.DONE;
        }

        // "Back up now" / "Re-check": ask the PC about every file, also those it confirmed before —
        // they may have been deleted there since. The old list is kept until the PC has answered for all.
        boolean recheck = sp.getBoolean("recheck", false);

        // Fast path: nothing changed in MediaStore since the last complete pass.
        String gen = generationKey();
        if (!recheck && sp.getBoolean("clean", false) && gen.equals(sp.getString("gen", ""))) {
            int got = pullFromPc(pc, token);
            finish(pcName, got, got > 0 ? "Got " + got + " file" + (got == 1 ? "" : "s") + " from " + pcName : "Up to date");
            return Result.DONE;
        }

        status("Indexing…");
        LongSet synced = new LongSet(syncedFile(), recheck);
        LongSet skipped = new LongSet(skippedFile(), true); // in folders the PC excludes: asked again each time, never sent
        List<Item> pending = scan(synced);
        if (stopped) return Result.RETRY_LATER;

        // Ask the PC which of the not-yet-confirmed files it actually needs.
        List<Item> needed = new ArrayList<>();
        try {
            for (int i = 0; i < pending.size() && !stopped; i += 1000) {
                List<Item> batch = pending.subList(i, Math.min(pending.size(), i + 1000));
                StringBuilder sb = new StringBuilder();
                Map<Long, Item> byKey = new HashMap<>();
                for (Item it : batch) {
                    byKey.put(it.key, it);
                    sb.append(it.key).append('\t').append(clean(it.bucket)).append('\t').append(clean(it.name))
                            .append('\t').append(it.size).append('\t').append(it.mtime).append('\n');
                }
                Net.Resp r = Net.request(pc.base() + "/check", "POST", token, sb.toString().getBytes(StandardCharsets.UTF_8), 60000,
                        new String[]{"X-Skip", "1", "X-Fresh", recheck && i == 0 ? "1" : "0"});
                if (r.code != 200) {
                    status(r.code == 503 ? pcName + ": " + r.body.trim() : "PC error " + r.code);
                    if (!recheck) synced.save();
                    return Result.DONE;
                }
                Set<Long> want = new java.util.HashSet<>();
                for (String line : r.body.split("\n")) {
                    String[] p = line.split("\t");
                    if (p.length < 2) continue;
                    long k = Long.parseLong(p[0]);
                    Item it = byKey.get(k);
                    if (it == null) continue;
                    it.offset = Long.parseLong(p[1]);
                    want.add(k);
                    if (it.offset < 0) skipped.add(k); else needed.add(it);
                }
                for (Item it : batch) if (!want.contains(it.key)) synced.add(it.key); // PC already has it
            }
        } catch (IOException e) {
            if (!recheck) synced.save();
            status("Connection lost — will resume");
            return Result.RETRY_LATER;
        }
        if (stopped) {
            if (!recheck) synced.save();
            status("Paused — will resume");
            return Result.RETRY_LATER;
        }
        synced.save();
        skipped.save();
        if (recheck) sp.edit().remove("recheck").apply();

        // newest first: recent photos are the most valuable
        Collections.sort(needed, (a, b) -> Long.compare(b.mtime, a.mtime));
        long totalBytes = 0;
        for (Item it : needed) totalBytes += it.size - it.offset;

        int done = 0, gone = 0, failed = 0;
        long sent = 0;
        String stoppedWhy = null;
        Result result = Result.DONE;
        for (Item it : needed) {
            if (stopped) { result = Result.RETRY_LATER; break; }
            String line = (done + gone + failed + 1) + " of " + needed.size() + " via " + via;
            status("Backing up " + line);
            notifyProgress(line, totalBytes == 0 ? 0 : (int) (100 * sent / totalBytes));
            try {
                int code = upload(pc, token, it);
                if (code == 409) code = upload(pc, token, it); // offset corrected, retry once
                if (code == 200) {
                    synced.add(it.key);
                    done++;
                    sent += it.size - it.offset;
                    if (done % 10 == 0) synced.save();
                    sp.edit().putInt("pending", needed.size() - done - gone).apply();
                } else if (code == 503) {
                    stoppedWhy = pcName + " paused transfers";
                    break;
                } else if (code == 401) {
                    stoppedWhy = "PC doesn't recognise this phone — pair again";
                    break;
                } else if (code == GONE) {
                    gone++;
                } else {
                    failed++; // this one can't be read or stored right now: go on with the others, try it again next time
                }
            } catch (IOException e) {
                result = Result.RETRY_LATER;
                break;
            }
        }
        synced.save();
        try { Net.request(pc.base() + "/end", "POST", token, new byte[0], 5000, null); } catch (IOException ignored) { }
        int got = result == Result.DONE && !stopped ? pullFromPc(pc, token) : 0;
        cancelNotification();

        boolean complete = done + gone == needed.size() && result == Result.DONE && !stopped;
        if (complete) {
            sp.edit().putBoolean("clean", true).putString("gen", gen).putInt("pending", 0)
                    .remove("held").remove("heldBytes").remove("approved").apply();
            Approvals.update(ctx, 0, 0, 0); // everything is on the PC now — nothing left to approve
            String msg = done == 0 ? "Up to date" : "Backed up " + done + " file" + (done == 1 ? "" : "s");
            if (got > 0) msg += (done == 0 ? " · got " : ", got ") + got + " from " + pcName;
            finish(pcName, done + got, msg);
        } else {
            sp.edit().putBoolean("clean", false).apply();
            if (stoppedWhy != null) status(stoppedWhy);
            else if (failed > 0 && result == Result.DONE)
                finish(pcName, done, (done > 0 ? "Backed up " + done + " · " : "") + failed + " file" + (failed == 1 ? "" : "s") + " couldn't be copied — will try again");
            else if (result == Result.RETRY_LATER) status("Paused at " + done + " of " + needed.size() + " — will resume");
        }
        return result;
    }

    /** PC → phone copy into the folder picked in the app (USB / same network only). Returns files copied. */
    private int pullFromPc(Net.Pc pc, String token) {
        android.net.Uri tree = Pull.tree(sp);
        if (tree == null || stopped) return 0;
        try {
            int n = new Pull(ctx, tree).run(pc, token, new Pull.Progress() {
                public void update(String line, int pct) { status(line); notifyProgress(line, pct); }
                public boolean stopped() { return stopped; }
            });
            cancelNotification();
            return Math.max(0, n);
        } catch (SecurityException e) {
            sp.edit().remove("pushTree").apply(); // folder access was revoked — ask again in the app
            return 0;
        } catch (IOException e) {
            cancelNotification();
            return 0;
        }
    }

    // ======================= internet relay (PC not on this network) =======================

    /** fileId -> {key, sentAtMillis}: files sent via relay that the PC hasn't confirmed yet. */
    private Map<String, long[]> loadRelayed() {
        Map<String, long[]> m = new HashMap<>();
        java.io.File f = new java.io.File(ctx.getFilesDir(), "relayed.txt");
        if (!f.exists()) return m;
        try (java.io.BufferedReader r = new java.io.BufferedReader(new java.io.FileReader(f))) {
            String line;
            while ((line = r.readLine()) != null) {
                String[] p = line.split("\t");
                if (p.length == 3) m.put(p[0], new long[]{Long.parseLong(p[1]), Long.parseLong(p[2])});
            }
        } catch (Exception ignored) { }
        return m;
    }

    private void saveRelayed(Map<String, long[]> m) {
        StringBuilder sb = new StringBuilder();
        for (Map.Entry<String, long[]> e : m.entrySet())
            sb.append(e.getKey()).append('\t').append(e.getValue()[0]).append('\t').append(e.getValue()[1]).append('\n');
        java.io.File f = new java.io.File(ctx.getFilesDir(), "relayed.txt"), tmp = new java.io.File(f.getPath() + ".tmp");
        try (java.io.FileWriter w = new java.io.FileWriter(tmp)) {
            w.write(sb.toString());
        } catch (IOException e) { return; }
        //noinspection ResultOfMethodCallIgnored
        tmp.renameTo(f);
    }

    private static final long RESEND_AFTER = 30L * 3600 * 1000; // relay wipes data after 24 h; resend if PC never took it

    private Result runRelay(Relay relay) {
        String pcName = sp.getString("pcName", "PC");
        LongSet synced = new LongSet(syncedFile());
        Map<String, long[]> relayed = loadRelayed();
        if (relayed.values().removeIf(v -> synced.contains(v[0]))) saveRelayed(relayed); // confirmed meanwhile over LAN/USB
        long now = System.currentTimeMillis();
        try {
            // 1) receipts: files the PC has saved (and already deleted from the relay)
            if (!relayed.isEmpty() || sp.getBoolean("relayReceipts", true)) {
                sp.edit().putBoolean("relayReceipts", false).apply();
                byte[] list = relay.call("GET", "/api/list", relay.devId + "/done/", null);
                boolean any = false;
                if (list != null) for (String line : new String(list, StandardCharsets.UTF_8).split("\n")) {
                    if (line.trim().isEmpty()) continue;
                    any = true;
                    String path = line.split("\t")[0];
                    String fid = path.substring(path.lastIndexOf('/') + 1);
                    long[] v = relayed.remove(fid);
                    if (v != null) synced.add(v[0]);
                }
                if (any) { // all receipts read: clear them from the relay
                    synced.save();
                    saveRelayed(relayed);
                    relay.call("DELETE", "/api/blob", relay.devId + "/done/", null);
                }
            }

            // 2) nothing new on the phone and nothing overdue → done
            String gen = generationKey();
            boolean overdue = false;
            for (long[] v : relayed.values()) if (now - v[1] > RESEND_AFTER) overdue = true;
            if (gen.equals(sp.getString("relayGen", "")) && !overdue) {
                String held = sp.getString("held", "");
                status((relayed.isEmpty() ? "Up to date" : relayed.size() + " sent via internet — waiting for " + pcName)
                        + (held.isEmpty() ? "" : " · " + held.split(",").length + " large waiting for your OK"));
                return Result.DONE;
            }

            // 3) upload what the PC hasn't confirmed, newest first
            status("Indexing…");
            List<Item> pending = scan(synced);
            if (stopped) { status("Paused — will resume"); return Result.RETRY_LATER; }
            LongSet skipped = new LongSet(skippedFile()); // the PC said it doesn't want these
            pending.removeIf(it -> skipped.contains(it.key));
            List<Item> todo = new ArrayList<>();
            // files above the limit wait for the user's OK (internet relay only; USB/Wi-Fi at home is never limited)
            long limit = Relay.limitBytes(sp);
            Set<String> approved = new java.util.HashSet<>(sp.getStringSet("approved", Collections.<String>emptySet()));
            Set<String> stillPending = new java.util.HashSet<>();
            List<String> held = new ArrayList<>();
            long heldBytes = 0;
            for (Item it : pending) {
                String f = fid(it.key);
                stillPending.add(f);
                long[] v = relayed.get(f);
                if (v != null && now - v[1] <= RESEND_AFTER) continue;
                if (limit > 0 && it.size > limit && !approved.contains(f)) { held.add(f); heldBytes += it.size; continue; }
                todo.add(it);
            }
            approved.retainAll(stillPending); // forget approvals for files that are already on the PC
            sp.edit().putStringSet("approved", approved).putString("held", android.text.TextUtils.join(",", held))
                    .putLong("heldBytes", heldBytes).apply();
            Approvals.update(ctx, held.size(), heldBytes, limit);
            Collections.sort(todo, (a, b) -> Long.compare(b.mtime, a.mtime));
            long total = 0, sent = 0;
            for (Item it : todo) total += it.size;
            int done = 0, failed = 0;
            for (Item it : todo) {
                if (stopped) break;
                String line = (done + failed + 1) + " of " + todo.size() + " via internet";
                status("Backing up " + line);
                notifyProgress(line, total == 0 ? 0 : (int) (100 * sent / total));
                if (!relayUpload(relay, it)) { failed++; continue; }
                relayed.put(fid(it.key), new long[]{it.key, System.currentTimeMillis()});
                saveRelayed(relayed);
                relay.call("PUT", "/api/blob", relay.devId + "/flag", new byte[]{49}); // tells the PC there's something
                done++;
                sent += it.size;
                sp.edit().putInt("pending", todo.size() - done).apply();
            }
            cancelNotification();
            if (done > 0) sp.edit().putBoolean("relayDirty", true).apply();
            relay.maybeFetchStats(); // only after real transfers, at most once a day
            if (stopped) { status("Paused at " + done + " of " + todo.size() + " — will resume"); return Result.RETRY_LATER; }
            // files that couldn't be read are tried again on the next run, not only when a new photo appears
            sp.edit().putString("relayGen", failed == 0 ? gen : "").putString("via", "internet").putInt("pending", failed).apply();
            String msg = done == 0 ? (relayed.isEmpty() ? (failed == 0 ? "Up to date" : failed + " couldn't be read — will try again")
                    : relayed.size() + " sent via internet — waiting for " + pcName)
                    : "Sent " + done + " file" + (done == 1 ? "" : "s") + " via internet";
            if (!held.isEmpty()) msg += " · " + held.size() + " large waiting for your OK";
            finish(pcName, done, msg);
            return Result.DONE;
        } catch (IOException e) {
            cancelNotification();
            status("Internet backup interrupted — will resume");
            return Result.RETRY_LATER;
        }
    }

    private static String fid(long key) { return String.format("%016x", key); }

    /** Encrypts and uploads one file in 4 MB parts, resuming at the last part that made it. Meta goes last. */
    private boolean relayUpload(Relay relay, Item it) throws IOException {
        String fid = fid(it.key);
        String prefix = relay.devId + "/" + fid + "/";
        ParcelFileDescriptor pfd = openOriginal(it);
        if (pfd == null) return false;
        int parts = (int) ((it.size + Relay.PART - 1) / Relay.PART);
        // the relay deletes parts after 24 h: a file begun long ago starts over, or its first parts would be missing
        String cur = fid + ":" + it.size;
        long now = System.currentTimeMillis();
        boolean resume = cur.equals(sp.getString("relayCur", "")) && Math.abs(now - sp.getLong("relayCurAt", 0)) < 20L * 3600 * 1000;
        int start = resume ? sp.getInt("relayPart", 0) : 0;
        if (!resume) sp.edit().putString("relayCur", cur).putInt("relayPart", 0).putLong("relayCurAt", now).apply();
        try (FileInputStream in = new FileInputStream(pfd.getFileDescriptor())) {
            byte[] buf = new byte[(int) Math.min(Relay.PART, it.size)];
            for (int i = start; i < parts; i++) {
                if (stopped) throw new IOException("stopped");
                long off = (long) i * Relay.PART;
                int len = (int) Math.min(Relay.PART, it.size - off);
                in.getChannel().position(off);
                int got = 0;
                while (got < len) {
                    int n = in.read(buf, got, len - got);
                    if (n < 0) return false; // file changed under us
                    got += n;
                }
                relay.call("PUT", "/api/blob", prefix + i, relay.seal(fid + "/" + i, buf, len));
                sp.edit().putInt("relayPart", i + 1).apply();
            }
            String meta = clean(it.bucket) + "\t" + clean(it.name) + "\t" + it.size + "\t" + it.mtime + "\t" + parts;
            byte[] m = meta.getBytes(StandardCharsets.UTF_8);
            relay.call("PUT", "/api/blob", prefix + "m", relay.seal(fid + "/m", m, m.length));
            sp.edit().remove("relayCur").remove("relayPart").remove("relayCurAt").apply();
            return true;
        } finally {
            try { pfd.close(); } catch (IOException ignored) { }
        }
    }

    private void finish(String pcName, int files, String msg) {
        SharedPreferences.Editor e = sp.edit().putLong("lastSync", System.currentTimeMillis());
        if (files > 0) e.putInt("lastFiles", files);
        e.apply();
        status(msg);
    }

    private static String clean(String s) {
        return s == null ? "" : s.replace('\t', ' ').replace('\n', ' ');
    }

    private java.io.File syncedFile() { return new java.io.File(ctx.getFilesDir(), "synced-" + sp.getString("pcId", "x") + ".bin"); }
    private java.io.File skippedFile() { return new java.io.File(ctx.getFilesDir(), "skipped-" + sp.getString("pcId", "x") + ".bin"); }

    /** upload() results that aren't HTTP codes. */
    private static final int GONE = -1, UNREADABLE = -2;

    /** Opens the original file, or returns null if it can't be read now. Corrects it.size if the index is out of date. */
    private ParcelFileDescriptor openOriginal(Item it) {
        Uri uri = it.uri;
        if (ctx.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) == PackageManager.PERMISSION_GRANTED)
            uri = MediaStore.setRequireOriginal(uri); // keep GPS EXIF intact
        ParcelFileDescriptor pfd = null;
        try {
            pfd = ctx.getContentResolver().openFileDescriptor(uri, "r");
            if (pfd == null) return null;
            android.system.StructStat st = android.system.Os.fstat(pfd.getFileDescriptor());
            if (android.system.OsConstants.S_ISREG(st.st_mode) && st.st_size != it.size) {
                // still being written? then later; otherwise trust the file, not the index
                if (st.st_size == 0 || Math.abs(System.currentTimeMillis() / 1000 - st.st_mtime) < 60) { pfd.close(); return null; }
                it.size = st.st_size;
                it.offset = 0;
            }
            return pfd;
        } catch (Exception e) {
            if (pfd != null) try { pfd.close(); } catch (IOException ignored) { }
            return null;
        }
    }

    /** Whether the photo library still lists this file (false = deleted on the phone since the scan). */
    private boolean stillListed(Item it) {
        try (Cursor c = ctx.getContentResolver().query(it.uri, new String[]{MediaStore.MediaColumns._ID}, null, null, null)) {
            return c == null || c.getCount() > 0;
        } catch (Exception e) { return true; }
    }

    /** Streams one file from MediaStore straight to the PC socket, starting at the PC's partial offset. */
    private int upload(Net.Pc pc, String token, Item it) throws IOException {
        ParcelFileDescriptor pfd = openOriginal(it);
        if (pfd == null) return stillListed(it) ? UNREADABLE : GONE;
        HttpURLConnection c = Net.open(pc.base() + "/upload", "PUT", token, 120000);
        current = c;
        try (FileInputStream in = new FileInputStream(pfd.getFileDescriptor())) {
            long len = it.size - it.offset;
            in.getChannel().position(it.offset);
            c.setDoOutput(true);
            c.setFixedLengthStreamingMode(len);
            c.setRequestProperty("X-Bucket", Net.enc(it.bucket));
            c.setRequestProperty("X-Name", Net.enc(it.name));
            c.setRequestProperty("X-Size", String.valueOf(it.size));
            c.setRequestProperty("X-Mtime", String.valueOf(it.mtime));
            c.setRequestProperty("X-Offset", String.valueOf(it.offset));
            OutputStream os = c.getOutputStream();
            byte[] buf = new byte[128 * 1024];
            long left = len;
            while (left > 0) {
                if (stopped) throw new IOException("stopped");
                int n = in.read(buf, 0, (int) Math.min(buf.length, left));
                if (n < 0) throw new IOException("file shrank");
                os.write(buf, 0, n);
                left -= n;
            }
            os.close();
            int code = c.getResponseCode();
            if (code == 409) {
                InputStream es = c.getErrorStream();
                String body = es == null ? "0" : Net.readAll(es).trim();
                try { it.offset = Long.parseLong(body); } catch (NumberFormatException e) { it.offset = 0; }
            } else {
                InputStream is = code >= 400 ? c.getErrorStream() : c.getInputStream();
                if (is != null) Net.readAll(is);
            }
            return code;
        } finally {
            current = null;
            c.disconnect();
            try { pfd.close(); } catch (IOException ignored) { }
        }
    }

    private String generationKey() {
        StringBuilder sb = new StringBuilder(sp.getBoolean("videos", true) ? "v" : "i");
        try {
            for (String vol : MediaStore.getExternalVolumeNames(ctx))
                sb.append('|').append(vol).append(':').append(MediaStore.getGeneration(ctx, vol));
        } catch (Exception e) {
            sb.append('|').append(System.currentTimeMillis());
        }
        return sb.toString();
    }

    /** One query over the MediaStore index; returns only items not already confirmed on the PC. */
    private List<Item> scan(LongSet synced) {
        boolean videos = sp.getBoolean("videos", true);
        List<Item> out = new ArrayList<>();
        String[] proj = {
                MediaStore.Files.FileColumns._ID, MediaStore.MediaColumns.VOLUME_NAME,
                MediaStore.MediaColumns.BUCKET_DISPLAY_NAME, MediaStore.MediaColumns.DISPLAY_NAME,
                MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DATE_MODIFIED, MediaStore.Files.FileColumns.MEDIA_TYPE,
                MediaStore.MediaColumns.RELATIVE_PATH
        };
        String sel = MediaStore.Files.FileColumns.MEDIA_TYPE + (videos ? " IN (1,3)" : " = 1") + " AND " + MediaStore.MediaColumns.SIZE + " > 0";
        android.net.Uri pushTree = Pull.tree(sp); // files that came FROM the PC are never sent back to it
        try (Cursor c = ctx.getContentResolver().query(MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL), proj, sel, null, null)) {
            if (c == null) throw new IllegalStateException("photo library isn't available"); // not the same as "no photos"
            while (c.moveToNext() && !stopped) {
                long id = c.getLong(0);
                String vol = c.getString(1);
                long size = c.getLong(4), mtime = c.getLong(5);
                long key = key(vol, id, size, mtime);
                if (synced.contains(key)) continue;
                if (pushTree != null && Pull.isInside(pushTree, vol, c.getString(7))) continue;
                Item it = new Item();
                it.key = key;
                it.bucket = c.isNull(2) ? "Other" : c.getString(2);
                it.name = c.getString(3);
                it.size = size;
                it.mtime = mtime;
                it.uri = c.getInt(6) == 3
                        ? ContentUris.withAppendedId(MediaStore.Video.Media.getContentUri(vol), id)
                        : ContentUris.withAppendedId(MediaStore.Images.Media.getContentUri(vol), id);
                if (it.name != null) out.add(it);
            }
        }
        sp.edit().putInt("indexed", out.size()).apply();
        return out;
    }

    static final class Recent { Uri uri; boolean video, backedUp; }

    /** Newest photos/videos with whether the PC has confirmed them (for the app's preview strip). */
    List<Recent> recent(int n) {
        List<Recent> out = new ArrayList<>();
        LongSet synced = new LongSet(syncedFile());
        String[] proj = {MediaStore.Files.FileColumns._ID, MediaStore.MediaColumns.VOLUME_NAME, MediaStore.MediaColumns.SIZE,
                MediaStore.MediaColumns.DATE_MODIFIED, MediaStore.Files.FileColumns.MEDIA_TYPE};
        android.os.Bundle q = new android.os.Bundle();
        String sel = MediaStore.Files.FileColumns.MEDIA_TYPE + " IN (1,3) AND " + MediaStore.MediaColumns.SIZE + " > 0";
        Uri pushTree = Pull.tree(sp);
        if (pushTree != null) { // files received from the PC aren't "waiting for backup"
            sel += " AND (" + MediaStore.MediaColumns.RELATIVE_PATH + " IS NULL OR " + MediaStore.MediaColumns.RELATIVE_PATH + " NOT LIKE ?)";
            q.putStringArray(android.content.ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, new String[]{Pull.label(pushTree) + "/%"});
        }
        q.putString(android.content.ContentResolver.QUERY_ARG_SQL_SELECTION, sel);
        q.putStringArray(android.content.ContentResolver.QUERY_ARG_SORT_COLUMNS, new String[]{MediaStore.MediaColumns.DATE_MODIFIED});
        q.putInt(android.content.ContentResolver.QUERY_ARG_SORT_DIRECTION, android.content.ContentResolver.QUERY_SORT_DIRECTION_DESCENDING);
        q.putInt(android.content.ContentResolver.QUERY_ARG_LIMIT, n);
        try (Cursor c = ctx.getContentResolver().query(MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL), proj, q, null)) {
            while (c != null && c.moveToNext()) {
                long id = c.getLong(0);
                String vol = c.getString(1);
                Recent r = new Recent();
                r.video = c.getInt(4) == 3;
                r.backedUp = synced.contains(key(vol, id, c.getLong(2), c.getLong(3)));
                r.uri = ContentUris.withAppendedId(r.video ? MediaStore.Video.Media.getContentUri(vol) : MediaStore.Images.Media.getContentUri(vol), id);
                out.add(r);
            }
        } catch (Exception ignored) { }
        return out;
    }

    private static long key(String vol, long id, long size, long mtime) {
        long h = 0xcbf29ce484222325L;
        String s = vol + "/" + id + "/" + size + "/" + mtime;
        for (int i = 0; i < s.length(); i++) { h ^= s.charAt(i); h *= 0x100000001b3L; }
        return h;
    }

    static boolean hasMediaPermission(Context c) {
        return c.checkSelfPermission(Manifest.permission.READ_MEDIA_IMAGES) == PackageManager.PERMISSION_GRANTED
                || c.checkSelfPermission(Manifest.permission.READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
    }

    // ---- progress notification ----
    private void notifyProgress(String text, int pct) {
        NotificationManager nm = ctx.getSystemService(NotificationManager.class);
        if (nm.getNotificationChannel("sync") == null)
            nm.createNotificationChannel(new NotificationChannel("sync", "Backup progress", NotificationManager.IMPORTANCE_LOW));
        PendingIntent pi = PendingIntent.getActivity(ctx, 0, new Intent(ctx, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        Notification n = new Notification.Builder(ctx, "sync")
                .setSmallIcon(R.drawable.ic_notif)
                .setContentTitle("Backing up to PC")
                .setContentText(text)
                .setProgress(100, pct, false)
                .setOngoing(true)
                .setOnlyAlertOnce(true)
                .setContentIntent(pi)
                .build();
        try { nm.notify(NOTIF_ID, n); } catch (SecurityException ignored) { }
        sp.edit().putInt("progress", pct).apply(); // the app shows the same progress
    }

    void cancelNotification() {
        ctx.getSystemService(NotificationManager.class).cancel(NOTIF_ID);
        sp.edit().remove("progress").apply();
    }
}
