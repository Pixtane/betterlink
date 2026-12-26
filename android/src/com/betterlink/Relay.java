package com.betterlink;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.util.Base64;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;

import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Optional internet relay (store-and-forward through the PC owner's own server).
 * Everything sent is end-to-end encrypted with a per-phone secret only this phone and its PC know:
 * blob = IV(16) | AES-256-CBC(encKey, plain) | HMAC-SHA256(macKey, aad | IV | ct)  — same as the PC's E2E class.
 * The relay sees only opaque ids and ciphertext.
 */
final class Relay {
    static final int PART = 4_000_000; // stays under the relay's 4.5 MB request limit after encryption

    final String url, key, devId;
    private SharedPreferences sp;
    final byte[] encKey, macKey;
    private final SecureRandom rnd = new SecureRandom();

    private Relay(String url, String key, String devId, byte[] secret) {
        this.url = url; this.key = key; this.devId = devId;
        encKey = hmac(secret, "betterlink-enc".getBytes(StandardCharsets.US_ASCII));
        macKey = hmac(secret, "betterlink-mac".getBytes(StandardCharsets.US_ASCII));
    }

    /** Null unless the PC has configured a relay and the user hasn't switched it off. */
    static Relay from(SharedPreferences sp) {
        String url = sp.getString("relayUrl", ""), key = sp.getString("relayKey", ""),
                id = sp.getString("relayId", ""), sec = sp.getString("relaySecret", "");
        if (!sp.getBoolean("relayOn", true) || url.isEmpty() || key.length() < 32 || id.isEmpty() || sec.isEmpty()) return null;
        try {
            Relay r = new Relay(url, key, id, Base64.decode(sec, Base64.DEFAULT));
            r.sp = sp;
            return r;
        } catch (Exception e) { return null; }
    }

    /** Store relay settings delivered by the PC over the pinned TLS channel (/hello lines 5–8). */
    static void save(SharedPreferences sp, String[] hello) {
        String url = hello.length > 5 ? hello[5].trim() : "";
        String id = hello.length > 7 ? hello[7].trim() : "";
        SharedPreferences.Editor e = sp.edit()
                .putString("relayUrl", url)
                .putString("relayKey", hello.length > 6 ? hello[6].trim() : "")
                .putString("relayId", hello.length > 7 ? hello[7].trim() : "")
                .putString("relaySecret", hello.length > 8 ? hello[8].trim() : "");
        if (!id.equals(sp.getString("relayId", ""))) e.remove("relayGen").remove("relayCur").remove("relayPart").remove("relayCurAt");
        // large-file limit: newest change wins (the PC already merged ours from the request headers)
        String[] lim = hello.length > 9 ? hello[9].trim().split(",") : new String[0];
        if (lim.length == 3) try {
            long at = Long.parseLong(lim[2]);
            int mb = Integer.parseInt(lim[1]);
            if (at > sp.getLong("relayLimitAt", 0) && mb > 0) // PC changed it more recently: adopt, and re-evaluate held files
                e.putBoolean("relayLimitOn", lim[0].equals("1")).putInt("relayLimitMB", mb).putLong("relayLimitAt", at).remove("relayGen");
        } catch (NumberFormatException ignored) { }
        if (hello.length > 10 && hello[10].trim().split(",").length == 4) e.putString("pcUsage", hello[10].trim());
        if (hello.length > 11 && statsAt(hello[11].trim()) > statsAt(sp.getString("relayStats", "")))
            e.putString("relayStats", hello[11].trim());
        e.apply();
    }

    // ---------------- large-file limit (internet relay only) ----------------
    static long limitBytes(SharedPreferences sp) {
        return sp.getBoolean("relayLimitOn", true) ? sp.getInt("relayLimitMB", 25) * 1024L * 1024L : 0;
    }

    static void setLimit(SharedPreferences sp, boolean on, int mb) {
        if (sp.getBoolean("relayLimitOn", true) == on && sp.getInt("relayLimitMB", 25) == mb) return;
        sp.edit().putBoolean("relayLimitOn", on).putInt("relayLimitMB", Math.max(1, mb))
                .putLong("relayLimitAt", System.currentTimeMillis()).remove("relayGen").apply(); // re-evaluate held files
    }

    static String[] helloHeaders(SharedPreferences sp) {
        return new String[]{
                "X-Relay-Limit", (sp.getBoolean("relayLimitOn", true) ? "1" : "0") + "," + sp.getInt("relayLimitMB", 25) + "," + sp.getLong("relayLimitAt", 0),
                "X-Relay-Usage", usage(sp.getString("usage", "")),
                "X-Relay-Stats", sp.getString("relayStats", ""),
                "X-Push-Dest", Net.enc(Pull.tree(sp) == null ? "" : Pull.label(Pull.tree(sp)))};
    }

    // ---------------- usage counters (kept locally — costs nothing) ----------------
    /** "yyyy-MM,bytes,simpleOps,advancedOps", reset when the month changes. */
    static String usage(String s) {
        String month = new java.text.SimpleDateFormat("yyyy-MM", java.util.Locale.US) {{ setTimeZone(java.util.TimeZone.getTimeZone("UTC")); }}
                .format(new java.util.Date());
        String[] p = s == null ? new String[0] : s.split(",");
        return p.length == 4 && p[0].equals(month) ? s : month + ",0,0,0";
    }

    private void count(boolean advanced, long bytes) {
        if (sp == null) return;
        synchronized (Relay.class) {
            String[] p = usage(sp.getString("usage", "")).split(",");
            long b = Long.parseLong(p[1]) + bytes, si = Long.parseLong(p[2]) + (advanced ? 0 : 1), ad = Long.parseLong(p[3]) + (advanced ? 1 : 0);
            sp.edit().putString("usage", p[0] + "," + b + "," + si + "," + ad).apply();
        }
    }

    static long statsAt(String stats) {
        try { return stats == null || stats.isEmpty() ? 0 : Long.parseLong(stats.split(",")[0]); } catch (NumberFormatException e) { return 0; }
    }

    /** After files went through the relay, at most once per 24 h: how much is stored and the plan's limits. */
    void maybeFetchStats() {
        long now = System.currentTimeMillis();
        if (!sp.getBoolean("relayDirty", false) || now - statsAt(sp.getString("relayStats", "")) < 24L * 3600 * 1000) return;
        try {
            byte[] b = call("GET", "/api/stats", null, null);
            String[] p = b == null ? new String[0] : new String(b, StandardCharsets.UTF_8).trim().split("\t");
            if (p.length != 6) return;
            sp.edit().putString("relayStats", now + "," + android.text.TextUtils.join(",", p)).putBoolean("relayDirty", false).apply();
        } catch (IOException ignored) { }
    }

    /** Two lines for the UI: this month's relay use (phone + PC) against the relay's limits. */
    static String summary(SharedPreferences sp) {
        String[] me = usage(sp.getString("usage", "")).split(","), pc = usage(sp.getString("pcUsage", "")).split(",");
        long sent = Long.parseLong(me[1]), recv = Long.parseLong(pc[1]); // phone counts uploads, PC downloads
        long simple = Long.parseLong(me[2]) + Long.parseLong(pc[2]);
        long adv = Long.parseLong(me[3]) + Long.parseLong(pc[3]);
        String[] st = sp.getString("relayStats", "").split(",");
        String s = "This month: " + dec(sent) + " sent, " + dec(recv) + " received by PC";
        if (st.length == 7) {
            s += " (of " + dec(Long.parseLong(st[6])) + ")\nOperations: " + String.format(java.util.Locale.US, "%,d / %,d advanced, %,d / %,d simple", adv, Long.parseLong(st[4]), simple, Long.parseLong(st[5]))
                    + "\nStored on relay: " + dec(Long.parseLong(st[1])) + " of " + dec(Long.parseLong(st[3]))
                    + " · checked " + android.text.format.DateFormat.format("d MMM HH:mm", Long.parseLong(st[0]));
        } else {
            s += "\nOperations: " + adv + " advanced, " + simple + " simple · limits are checked after the first internet transfer";
        }
        return s;
    }

    /** Decimal units, as the hosting plan states its limits (1 GB = 1,000,000,000 bytes). */
    static String dec(long b) {
        if (b < 1000) return b + " B";
        if (b < 1000_000) return String.format(java.util.Locale.US, "%.0f kB", b / 1e3);
        if (b < 1000_000_000) return String.format(java.util.Locale.US, "%.1f MB", b / 1e6);
        return String.format(java.util.Locale.US, "%.2f GB", b / 1e9).replace(".00 GB", " GB");
    }

    static String size(long b) {
        if (b < 1024) return b + " B";
        if (b < 1024 * 1024) return String.format(java.util.Locale.US, "%.0f KB", b / 1024.0);
        if (b < 1024L * 1024 * 1024) return String.format(java.util.Locale.US, "%.1f MB", b / 1048576.0);
        return String.format(java.util.Locale.US, "%.2f GB", b / 1073741824.0);
    }

    /** Relay is used only on Wi-Fi (unmetered), never on mobile data. */
    static boolean onWifi(Context c) {
        ConnectivityManager cm = c.getSystemService(ConnectivityManager.class);
        NetworkCapabilities nc = cm.getNetworkCapabilities(cm.getActiveNetwork());
        return nc != null && nc.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                && nc.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
                && nc.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED);
    }

    // ---------------- crypto ----------------
    private static byte[] hmac(byte[] key, byte[] data) {
        try {
            Mac m = Mac.getInstance("HmacSHA256");
            m.init(new SecretKeySpec(key, "HmacSHA256"));
            return m.doFinal(data);
        } catch (Exception e) { throw new RuntimeException(e); }
    }

    byte[] seal(String aad, byte[] plain, int len) {
        try {
            byte[] iv = new byte[16];
            rnd.nextBytes(iv);
            Cipher c = Cipher.getInstance("AES/CBC/PKCS5Padding");
            c.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(encKey, "AES"), new IvParameterSpec(iv));
            byte[] ct = c.doFinal(plain, 0, len);
            Mac m = Mac.getInstance("HmacSHA256");
            m.init(new SecretKeySpec(macKey, "HmacSHA256"));
            m.update(aad.getBytes(StandardCharsets.UTF_8));
            m.update(iv);
            m.update(ct);
            byte[] tag = m.doFinal();
            byte[] out = new byte[16 + ct.length + 32];
            System.arraycopy(iv, 0, out, 0, 16);
            System.arraycopy(ct, 0, out, 16, ct.length);
            System.arraycopy(tag, 0, out, 16 + ct.length, 32);
            return out;
        } catch (Exception e) { throw new RuntimeException(e); }
    }

    // ---------------- HTTP (normal public-CA TLS to the relay) ----------------
    /** Returns body, or null on 404. */
    byte[] call(String method, String path, String p, byte[] body) throws IOException {
        String u = url + path + (p == null ? "" : "?p=" + URLEncoder.encode(p, "UTF-8"));
        // Blob billing: reads are "simple" operations; writes and lists (also inside DELETE / stats) are "advanced"
        boolean read = method.equals("GET") && path.equals("/api/blob");
        count(!read, body == null ? 0 : body.length);
        HttpURLConnection c = (HttpURLConnection) new URL(u).openConnection();
        try {
            c.setRequestMethod(method);
            c.setConnectTimeout(10000);
            c.setReadTimeout(60000);
            c.setRequestProperty("x-relay-key", key);
            if (body != null) {
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(body.length);
                c.setRequestProperty("content-type", "application/octet-stream");
                OutputStream os = c.getOutputStream();
                os.write(body);
                os.close();
            }
            int code = c.getResponseCode();
            if (code == 404) return null;
            if (code != 200) throw new IOException("relay " + code);
            InputStream is = c.getInputStream();
            ByteArrayOutputStream bo = new ByteArrayOutputStream();
            byte[] b = new byte[8192];
            int n;
            while ((n = is.read(b)) > 0) bo.write(b, 0, n);
            is.close();
            return bo.toByteArray();
        } finally {
            c.disconnect();
        }
    }
}
