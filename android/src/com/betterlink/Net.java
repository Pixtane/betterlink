package com.betterlink;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.os.Build;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.List;

import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

/** Minimal HTTP client for the BetterLink PC engine + UDP discovery. */
final class Net {
    static final int DEFAULT_PORT = 47800, DISCOVERY_PORT = 47801;

    static final class Resp {
        int code; String body = "";
        Resp(int c, String b) { code = c; body = b; }
    }

    static final class Pc {
        String host; int port; String id; String name;
        Pc(String h, int p, String i, String n) { host = h; port = p; id = i; name = n; }
        String base() { return "https://" + host + ":" + port; }
    }

    static String deviceName() {
        String m = Build.MODEL == null ? "Phone" : Build.MODEL;
        return m;
    }

    // ---------------- TLS with certificate pinning ----------------
    /** SHA-256 fingerprint (lowercase hex) of the paired PC's certificate. Set from prefs before syncing. */
    static volatile String pin = "";
    /** Fingerprint seen during a trust-on-first-use pairing handshake. */
    static volatile String seenFp = "";
    private static SSLSocketFactory pinnedFactory;
    private static String pinnedFor = "";

    static String sha256Hex(byte[] der) {
        try {
            byte[] h = MessageDigest.getInstance("SHA-256").digest(der);
            StringBuilder sb = new StringBuilder();
            for (byte b : h) sb.append(String.format("%02x", b & 255));
            return sb.toString();
        } catch (Exception e) { return ""; }
    }

    static String shortFp(String fp) {
        if (fp == null || fp.length() < 12) return "";
        String f = fp.substring(0, 12).toUpperCase();
        return f.substring(0, 4) + " " + f.substring(4, 8) + " " + f.substring(8, 12);
    }

    /** expected == null → accept any certificate but remember it (pairing only). */
    private static SSLSocketFactory factory(final String expected) {
        try {
            X509TrustManager tm = new X509TrustManager() {
                public void checkClientTrusted(X509Certificate[] c, String a) throws CertificateException { throw new CertificateException(); }
                public void checkServerTrusted(X509Certificate[] chain, String a) throws CertificateException {
                    if (chain == null || chain.length == 0) throw new CertificateException("no certificate");
                    String fp = sha256Hex(chain[0].getEncoded());
                    if (expected == null) { seenFp = fp; return; }
                    if (!fp.equalsIgnoreCase(expected)) throw new CertificateException("PC certificate does not match the paired one");
                }
                public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            };
            SSLContext ctx = SSLContext.getInstance("TLS");
            ctx.init(null, new TrustManager[]{tm}, null);
            return ctx.getSocketFactory();
        } catch (Exception e) {
            throw new RuntimeException(e);
        }
    }

    private static synchronized SSLSocketFactory pinned() {
        if (pinnedFactory == null || !pinnedFor.equals(pin)) { pinnedFactory = factory(pin); pinnedFor = pin; }
        return pinnedFactory;
    }

    static HttpURLConnection open(String url, String method, String token, int timeoutMs) throws IOException {
        return open(url, method, token, timeoutMs, false);
    }

    static HttpURLConnection open(String url, String method, String token, int timeoutMs, boolean firstUse) throws IOException {
        HttpURLConnection c = (HttpURLConnection) new URL(url).openConnection();
        if (c instanceof HttpsURLConnection) {
            HttpsURLConnection s = (HttpsURLConnection) c;
            if (!firstUse && (pin == null || pin.isEmpty())) throw new IOException("not paired securely");
            s.setSSLSocketFactory(firstUse ? factory(null) : pinned());
            s.setHostnameVerifier((h, ses) -> true); // identity is the pinned certificate, not a hostname
        }
        c.setRequestMethod(method);
        c.setConnectTimeout(Math.min(timeoutMs, 3000));
        c.setReadTimeout(timeoutMs);
        c.setUseCaches(false);
        if (token != null) c.setRequestProperty("X-Token", token);
        c.setRequestProperty("X-Device", enc(deviceName()));
        return c;
    }

    static Resp request(String url, String method, String token, byte[] body, int timeoutMs, String[] headers) throws IOException {
        return request(url, method, token, body, timeoutMs, headers, false);
    }

    static Resp request(String url, String method, String token, byte[] body, int timeoutMs, String[] headers, boolean firstUse) throws IOException {
        HttpURLConnection c = open(url, method, token, timeoutMs, firstUse);
        try {
            if (headers != null) for (int i = 0; i + 1 < headers.length; i += 2) c.setRequestProperty(headers[i], headers[i + 1]);
            if (body != null) {
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(body.length);
                OutputStream os = c.getOutputStream();
                os.write(body);
                os.close();
            }
            int code = c.getResponseCode();
            InputStream is = code >= 400 ? c.getErrorStream() : c.getInputStream();
            return new Resp(code, is == null ? "" : readAll(is));
        } finally {
            c.disconnect();
        }
    }

    static String readAll(InputStream is) throws IOException {
        ByteArrayOutputStream bo = new ByteArrayOutputStream();
        byte[] b = new byte[8192];
        int n;
        while ((n = is.read(b)) > 0) bo.write(b, 0, n);
        is.close();
        return new String(bo.toByteArray(), StandardCharsets.UTF_8);
    }

    static String enc(String s) {
        try { return URLEncoder.encode(s, "UTF-8").replace("+", "%20"); } catch (Exception e) { return s; }
    }

    /** Broadcasts a discovery packet on the LAN and collects replies for ~1.2 s. */
    static List<Pc> discover(Context ctx) {
        List<Pc> found = new ArrayList<>();
        DatagramSocket s = null;
        try {
            s = new DatagramSocket();
            s.setBroadcast(true);
            s.setSoTimeout(1200);
            byte[] msg = "BETTERLINK_DISCOVER".getBytes(StandardCharsets.US_ASCII);
            List<InetAddress> targets = new ArrayList<>();
            targets.add(InetAddress.getByName("255.255.255.255"));
            InetAddress sub = subnetBroadcast(ctx);
            if (sub != null) targets.add(sub);
            for (int round = 0; round < 2 && found.isEmpty(); round++) {
                for (InetAddress t : targets) {
                    try { s.send(new DatagramPacket(msg, msg.length, t, DISCOVERY_PORT)); } catch (IOException ignored) { }
                }
                long end = System.currentTimeMillis() + 1200;
                byte[] buf = new byte[512];
                while (System.currentTimeMillis() < end) {
                    DatagramPacket p = new DatagramPacket(buf, buf.length);
                    try { s.receive(p); } catch (SocketTimeoutException e) { break; }
                    String r = new String(p.getData(), 0, p.getLength(), StandardCharsets.UTF_8);
                    String[] a = r.split(" ", 4);
                    if (a.length >= 4 && a[0].equals("BETTERLINK") && a[1].matches("[0-9]{1,5}")) {
                        String host = p.getAddress().getHostAddress();
                        boolean dup = false;
                        for (Pc x : found) if (x.id.equals(a[2])) dup = true;
                        if (!dup) found.add(new Pc(host, Integer.parseInt(a[1].trim()), a[2], a[3].trim()));
                    }
                }
            }
        } catch (IOException ignored) {
        } finally {
            if (s != null) s.close();
        }
        return found;
    }

    static InetAddress subnetBroadcast(Context ctx) {
        try {
            ConnectivityManager cm = ctx.getSystemService(ConnectivityManager.class);
            LinkProperties lp = cm.getLinkProperties(cm.getActiveNetwork());
            if (lp == null) return null;
            for (LinkAddress la : lp.getLinkAddresses()) {
                if (!(la.getAddress() instanceof Inet4Address)) continue;
                byte[] a = la.getAddress().getAddress();
                int prefix = la.getPrefixLength();
                int ip = ((a[0] & 255) << 24) | ((a[1] & 255) << 16) | ((a[2] & 255) << 8) | (a[3] & 255);
                int mask = prefix == 0 ? 0 : -1 << (32 - prefix);
                int b = ip | ~mask;
                return InetAddress.getByAddress(new byte[]{(byte) (b >>> 24), (byte) (b >>> 16), (byte) (b >>> 8), (byte) b});
            }
        } catch (Exception ignored) { }
        return null;
    }

    /**
     * Finds the paired PC: USB first (adb reverse → 127.0.0.1), then last known LAN address, then discovery.
     * Returns null if not reachable. Sets result "hello" fields.
     */
    static Pc findPaired(Context ctx, String[] helloOut) {
        SharedPreferences p = Jobs.prefs(ctx);
        String token = p.getString("token", "");
        String pcId = p.getString("pcId", "");
        int port = p.getInt("port", DEFAULT_PORT);
        pin = p.getString("fp", "");
        helloHeaders = Relay.helloHeaders(p);
        List<Pc> tries = new ArrayList<>();
        tries.add(new Pc("127.0.0.1", port, pcId, "USB"));
        String last = p.getString("host", "");
        if (!last.isEmpty()) tries.add(new Pc(last, port, pcId, ""));
        for (Pc pc : tries) {
            String h = hello(pc, token, 2500);
            if (h != null) { helloOut[0] = h; return pc; }
        }
        for (Pc pc : discover(ctx)) {
            if (!pcId.isEmpty() && !pc.id.equals(pcId)) continue;
            String h = hello(pc, token, 4000);
            if (h != null) {
                p.edit().putString("host", pc.host).putInt("port", pc.port).apply();
                helloOut[0] = h;
                return pc;
            }
        }
        return null;
    }

    /** Relay limit / usage / stats sent along with /hello so phone and PC stay in sync. */
    static volatile String[] helloHeaders;

    /** Returns body of /hello ("ok\n..." or "401"), or null if unreachable. */
    static String hello(Pc pc, String token, int timeout) {
        try {
            Resp r = request(pc.base() + "/hello", "GET", token, null, timeout, helloHeaders);
            if (r.code == 401) return "401";
            if (r.code == 200 && r.body.startsWith("ok")) return r.body;
        } catch (IOException ignored) { }
        return null;
    }
}
