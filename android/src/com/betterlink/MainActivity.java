package com.betterlink;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PowerManager;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.Settings;
import android.widget.ProgressBar;
import android.text.InputType;
import android.text.format.DateUtils;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import java.util.List;

public class MainActivity extends Activity implements SharedPreferences.OnSharedPreferenceChangeListener {
    private SharedPreferences sp;
    static final String GUIDE = "https://betterlink.karasevych.com/guide";
    private static final int PICK_TREE = 5;
    private TextView status, detail, pc, pcSub, pullText, pullSub;
    private ProgressBar progress;
    private View permCard, dot;
    private LinearLayout recent;
    private long recentFor = -1;
    private Button permMedia, permNotif, permBattery;
    private Switch limitOn;
    private EditText limitMb;
    private long shownLimitAt = -1;

    private boolean showingLimit;

    private void showLimit() {
        shownLimitAt = sp.getLong("relayLimitAt", 0);
        boolean on = sp.getBoolean("relayLimitOn", true);
        showingLimit = true; // setChecked calls the listener, which would save the old text as the user's newest choice
        limitMb.setText(String.valueOf(sp.getInt("relayLimitMB", 25)));
        limitOn.setChecked(on);
        limitMb.setEnabled(on);
        showingLimit = false;
    }

    private void saveLimit() {
        if (showingLimit) return;
        int mb;
        try { mb = Integer.parseInt(limitMb.getText().toString().trim()); } catch (NumberFormatException e) { mb = 0; }
        if (mb < 1) { limitMb.setText(String.valueOf(sp.getInt("relayLimitMB", 25))); return; }
        Relay.setLimit(sp, limitOn.isChecked(), mb);
        shownLimitAt = sp.getLong("relayLimitAt", 0);
    }

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        setContentView(R.layout.activity_main);
        sp = Jobs.prefs(this);
        status = findViewById(R.id.status);
        detail = findViewById(R.id.detail);
        pc = findViewById(R.id.pc);
        pcSub = findViewById(R.id.pcSub);
        pullText = findViewById(R.id.pullText);
        pullSub = findViewById(R.id.pullSub);
        progress = findViewById(R.id.progress);
        dot = findViewById(R.id.dot);
        recent = findViewById(R.id.recent);
        permCard = findViewById(R.id.permCard);

        findViewById(R.id.guide).setOnClickListener(v -> {
            try { startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(GUIDE))); } catch (Exception ignored) { }
        });
        findViewById(R.id.pullChoose).setOnClickListener(v -> {
            Intent i = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE);
            i.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            try { startActivityForResult(i, PICK_TREE); } catch (Exception e) { Toast.makeText(this, "No file picker on this phone", Toast.LENGTH_LONG).show(); }
        });
        findViewById(R.id.pullOpen).setOnClickListener(v -> {
            Uri tree = Pull.tree(sp);
            if (tree == null) return;
            Uri doc = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree));
            Intent i = new Intent(Intent.ACTION_VIEW).setDataAndType(doc, DocumentsContract.Document.MIME_TYPE_DIR)
                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            try { startActivity(i); } catch (Exception e) { Toast.makeText(this, "Open it in your Files app: " + Pull.label(tree), Toast.LENGTH_LONG).show(); }
        });
        permMedia = findViewById(R.id.permMedia);
        permNotif = findViewById(R.id.permNotif);
        permBattery = findViewById(R.id.permBattery);

        findViewById(R.id.syncNow).setOnClickListener(v -> {
            // someone who presses this wants to be sure: compare with what is really on the PC now
            sp.edit().putBoolean("clean", false).putBoolean("recheck", true).apply();
            if (!Syncer.RUNNING.get()) sp.edit().putString("status", "Starting…").apply();
            Jobs.now(this);
        });
        findViewById(R.id.pair).setOnClickListener(v -> pairDialog());
        findViewById(R.id.recheck).setOnClickListener(v -> new AlertDialog.Builder(this)
                .setMessage("Ask the PC about every photo and video again? Only files the PC is missing are sent, including ones deleted there since.")
                .setPositiveButton("Re-check", (d, w) -> {
                    // the list of confirmed files stays until the PC answers: away from home everything would go over the internet again
                    sp.edit().putBoolean("clean", false).putBoolean("recheck", true).apply();
                    Jobs.now(this);
                })
                .setNegativeButton("Cancel", null).show());

        Switch charging = findViewById(R.id.onlyCharging);
        charging.setChecked(sp.getBoolean("onlyCharging", false));
        charging.setOnCheckedChangeListener((v, on) -> { sp.edit().putBoolean("onlyCharging", on).apply(); Jobs.scheduleAll(this); });
        Switch videos = findViewById(R.id.videos);
        videos.setChecked(sp.getBoolean("videos", true));
        videos.setOnCheckedChangeListener((v, on) -> { sp.edit().putBoolean("videos", on).putBoolean("clean", false).apply(); Jobs.scheduleAll(this); });

        Switch relayOn = findViewById(R.id.relayOn);
        relayOn.setChecked(sp.getBoolean("relayOn", true));
        relayOn.setOnCheckedChangeListener((v, on) -> sp.edit().putBoolean("relayOn", on).apply());

        // large-file limit: shared with the PC (newest change wins on the next local contact)
        limitOn = findViewById(R.id.limitOn);
        limitMb = findViewById(R.id.limitMb);
        limitOn.setOnCheckedChangeListener((v, on) -> { limitMb.setEnabled(on); saveLimit(); });
        limitMb.setOnFocusChangeListener((v, has) -> { if (!has) saveLimit(); });
        limitMb.setOnEditorActionListener((v, a, e) -> { saveLimit(); limitMb.clearFocus(); return false; });
        showLimit();
        findViewById(R.id.approve).setOnClickListener(v -> {
            Approvals.approveAll(this);
            Toast.makeText(this, "Sending over the internet…", Toast.LENGTH_SHORT).show();
        });

        permMedia.setOnClickListener(v -> ask(1, Build.VERSION.SDK_INT >= 33
                ? new String[]{Manifest.permission.READ_MEDIA_IMAGES, Manifest.permission.READ_MEDIA_VIDEO, Manifest.permission.ACCESS_MEDIA_LOCATION}
                : new String[]{Manifest.permission.READ_EXTERNAL_STORAGE, Manifest.permission.ACCESS_MEDIA_LOCATION})); // Android 11 and 12
        permNotif.setOnClickListener(v -> ask(2, Manifest.permission.POST_NOTIFICATIONS));
        permBattery.setOnClickListener(v -> {
            try {
                startActivity(new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:" + getPackageName())));
            } catch (Exception e) {
                startActivity(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS));
            }
        });
        Jobs.scheduleAll(this);
    }

    @Override
    protected void onResume() {
        super.onResume();
        sp.registerOnSharedPreferenceChangeListener(this);
        // the system ended the app in the middle of a backup: don't show it as still running
        if (!Syncer.RUNNING.get() && sp.contains("progress")) {
            new Syncer(this).cancelNotification();
            sp.edit().putString("status", "Paused — will resume").apply();
        }
        render();
    }

    @Override
    protected void onPause() {
        super.onPause();
        sp.unregisterOnSharedPreferenceChangeListener(this);
        if (limitMb.hasFocus()) saveLimit(); // typed, then left the app without pressing Done
    }

    @Override
    public void onSharedPreferenceChanged(SharedPreferences s, String key) {
        runOnUiThread(this::render);
    }

    @Override
    protected void onActivityResult(int req, int res, Intent data) {
        super.onActivityResult(req, res, data);
        if (req != PICK_TREE || res != RESULT_OK || data == null || data.getData() == null) return;
        Uri tree = data.getData();
        try {
            getContentResolver().takePersistableUriPermission(tree, Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
        } catch (SecurityException e) {
            Toast.makeText(this, "Couldn't get access to that folder", Toast.LENGTH_LONG).show();
            return;
        }
        // let go of the previously chosen folder
        Uri old = Pull.tree(sp);
        if (old != null && !old.equals(tree)) {
            try { getContentResolver().releasePersistableUriPermission(old, Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_WRITE_URI_PERMISSION); } catch (Exception ignored) { }
        }
        sp.edit().putString("pushTree", tree.toString()).putBoolean("clean", false).apply();
        Toast.makeText(this, "Files from your PC will go to " + Pull.label(tree), Toast.LENGTH_LONG).show();
        Jobs.now(this);
    }

    private long askedAt;

    private void ask(int code, String... permissions) {
        askedAt = SystemClock.elapsedRealtime();
        requestPermissions(permissions, code);
    }

    @Override
    public void onRequestPermissionsResult(int code, String[] p, int[] r) {
        render();
        // after two refusals Android answers "no" at once without asking: only the system settings can change it then
        boolean granted = r.length > 0 && r[0] == PackageManager.PERMISSION_GRANTED;
        if (!granted && r.length > 0 && SystemClock.elapsedRealtime() - askedAt < 400) {
            Toast.makeText(this, "Allow it under Permissions", Toast.LENGTH_LONG).show();
            startActivity(new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:" + getPackageName())));
        }
        if (code == 1 && Syncer.hasMediaPermission(this)) Jobs.now(this);
    }

    private boolean granted(String p) {
        return checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED;
    }

    private void render() {
        boolean paired = !sp.getString("token", "").isEmpty();
        String st = sp.getString("status", paired ? "Waiting for next sync" : "Pair with your PC to start");
        status.setText(st);
        long last = sp.getLong("lastSync", 0);
        StringBuilder d = new StringBuilder();
        if (last > 0) {
            d.append("Last check ").append(DateUtils.getRelativeTimeSpanString(last, System.currentTimeMillis(), DateUtils.MINUTE_IN_MILLIS));
            int files = sp.getInt("lastFiles", 0);
            if (files > 0) d.append(" · last batch ").append(files).append(" file").append(files == 1 ? "" : "s");
        } else d.append("Never synced yet");
        int pending = sp.getInt("pending", 0);
        if (pending > 0) d.append("\n").append(pending).append(" waiting to upload");
        detail.setText(d);
        int pct = sp.getInt("progress", -1);
        progress.setVisibility(pct >= 0 ? View.VISIBLE : View.GONE);
        if (pct >= 0) progress.setProgress(pct);
        int dotColor = !paired ? 0xFF9CA3AF : pct >= 0 ? 0xFF16A34A
                : st.toLowerCase(java.util.Locale.ROOT).matches("(?s).*(pause|not reachable|again|needs|error|battery saver|isn't available|drive is full|interrupted|lost).*") ? 0xFFD97706 : getColor(R.color.accent);
        dot.getBackground().setTint(dotColor);

        String via = sp.getString("via", "");
        String fp = sp.getString("fp", "");
        pc.setText(paired ? sp.getString("pcName", "PC") : "Not paired yet");
        pcSub.setText(!paired ? "Pair once over USB (plug in with USB debugging on) or Wi-Fi with a code from the PC app."
                : (via.isEmpty() ? "" : "Last connected via " + via + " · ")
                + (fp.isEmpty() ? "Not encrypted — pair again" : "🔒 Encrypted · PC key " + Net.shortFp(fp)));
        ((Button) findViewById(R.id.pair)).setText(paired ? "Pair again / switch PC" : "Pair with PC");
        findViewById(R.id.syncNow).setEnabled(paired);

        // PC -> phone
        findViewById(R.id.pullCard).setVisibility(paired ? View.VISIBLE : View.GONE);
        Uri tree = Pull.tree(sp);
        int shares = sp.getInt("pcShares", 0);
        if (tree == null) {
            pullText.setText("Get files from your PC on this phone");
            pullSub.setText("Choose a folder here, then pick folders in BetterLink on your PC (PC → Phone). They copy over USB or home Wi-Fi.");
        } else {
            pullText.setText("Saving to " + Pull.label(tree));
            int got = sp.getInt("pulledFiles", 0), wait = sp.getInt("pullPending", 0);
            pullSub.setText(shares == 0 ? "Nothing shared yet — on your PC open BetterLink → PC → Phone and add folders."
                    : got + " file" + (got == 1 ? "" : "s") + " from " + shares + " PC folder" + (shares == 1 ? "" : "s")
                    + (wait > 0 ? " · " + wait + " still to copy" : " · all copied"));
        }
        ((Button) findViewById(R.id.pullChoose)).setText(tree == null ? "Choose folder" : "Change folder");
        findViewById(R.id.pullOpen).setVisibility(tree == null ? View.GONE : View.VISIBLE);

        // latest photos with their backup state (reloaded when a sync finishes)
        long ls = sp.getLong("lastSync", 0);
        if (ls != recentFor && Syncer.hasMediaPermission(this)) { recentFor = ls; loadRecent(); }

        // the internet option only exists if the PC owner configured their own relay
        boolean hasRelay = !sp.getString("relayUrl", "").isEmpty();
        findViewById(R.id.relayBox).setVisibility(hasRelay ? View.VISIBLE : View.GONE);
        if (hasRelay) {
            // the PC may have changed the limit; don't overwrite while the user is typing
            if (sp.getLong("relayLimitAt", 0) != shownLimitAt && !limitMb.hasFocus()) showLimit();
            ((TextView) findViewById(R.id.relayStats)).setText(Relay.summary(sp));
        }
        String held = sp.getString("held", "");
        findViewById(R.id.heldCard).setVisibility(held.isEmpty() ? View.GONE : View.VISIBLE);
        if (!held.isEmpty()) {
            int n = held.split(",").length;
            ((TextView) findViewById(R.id.heldText)).setText(n + (n == 1 ? " file" : " files") + " (" + Relay.size(sp.getLong("heldBytes", 0))
                    + ") over " + sp.getInt("relayLimitMB", 25) + " MB. They'll go over USB or home Wi-Fi anyway — send now over the internet?");
        }

        boolean media = Syncer.hasMediaPermission(this);
        boolean notif = Build.VERSION.SDK_INT < 33 || granted(Manifest.permission.POST_NOTIFICATIONS); // older Android doesn't ask
        boolean battery = getSystemService(PowerManager.class).isIgnoringBatteryOptimizations(getPackageName());
        permMedia.setVisibility(media ? View.GONE : View.VISIBLE);
        permNotif.setVisibility(notif ? View.GONE : View.VISIBLE);
        permBattery.setVisibility(battery ? View.GONE : View.VISIBLE);
        permCard.setVisibility(media && notif && battery ? View.GONE : View.VISIBLE);
    }

    // ---------------- latest photos: thumbnail + backed-up badge; tap to open ----------------
    private void loadRecent() {
        final int px = (int) (96 * getResources().getDisplayMetrics().density);
        new Thread(() -> {
            List<Syncer.Recent> items = new Syncer(this).recent(15);
            List<android.graphics.Bitmap> thumbs = new java.util.ArrayList<>();
            for (Syncer.Recent r : items) {
                android.graphics.Bitmap b = null;
                try { b = getContentResolver().loadThumbnail(r.uri, new android.util.Size(px, px), null); } catch (Exception ignored) { }
                thumbs.add(b);
            }
            runOnUiThread(() -> showRecent(items, thumbs, px));
        }, "recent").start();
    }

    private void showRecent(List<Syncer.Recent> items, List<android.graphics.Bitmap> thumbs, int px) {
        if (isFinishing() || isDestroyed()) return;
        recent.removeAllViews();
        findViewById(R.id.recentCard).setVisibility(items.isEmpty() ? View.GONE : View.VISIBLE);
        int done = 0;
        float dp = getResources().getDisplayMetrics().density;
        for (int i = 0; i < items.size(); i++) {
            Syncer.Recent r = items.get(i);
            if (r.backedUp) done++;
            android.widget.FrameLayout f = new android.widget.FrameLayout(this);
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(px, px);
            lp.setMarginEnd((int) (8 * dp));
            f.setLayoutParams(lp);
            android.widget.ImageView iv = new android.widget.ImageView(this);
            iv.setScaleType(android.widget.ImageView.ScaleType.CENTER_CROP);
            iv.setBackgroundResource(R.drawable.thumb_bg);
            iv.setClipToOutline(true);
            if (thumbs.get(i) != null) iv.setImageBitmap(thumbs.get(i));
            f.addView(iv, new android.widget.FrameLayout.LayoutParams(px, px));
            TextView badge = new TextView(this);
            badge.setText(r.backedUp ? "✓" : r.video ? "▶" : "•••");
            badge.setTextColor(0xFFFFFFFF);
            badge.setTextSize(11);
            badge.setPadding((int) (6 * dp), (int) (1 * dp), (int) (6 * dp), (int) (1 * dp));
            android.graphics.drawable.GradientDrawable bg = new android.graphics.drawable.GradientDrawable();
            bg.setCornerRadius(8 * dp);
            bg.setColor(r.backedUp ? 0xE016A34A : 0xB0000000);
            badge.setBackground(bg);
            android.widget.FrameLayout.LayoutParams blp = new android.widget.FrameLayout.LayoutParams(
                    android.view.ViewGroup.LayoutParams.WRAP_CONTENT, android.view.ViewGroup.LayoutParams.WRAP_CONTENT,
                    android.view.Gravity.BOTTOM | android.view.Gravity.END);
            blp.setMargins(0, 0, (int) (5 * dp), (int) (5 * dp));
            f.addView(badge, blp);
            f.setOnClickListener(v -> {
                Intent view = new Intent(Intent.ACTION_VIEW).setDataAndType(r.uri, r.video ? "video/*" : "image/*")
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                try { startActivity(view); } catch (Exception ignored) { }
            });
            recent.addView(f);
        }
        ((TextView) findViewById(R.id.recentLegend)).setText("✓ on PC: " + done + " of " + items.size());
    }

    // ---------------- pairing over Wi-Fi ----------------
    private void pairDialog() {
        Toast.makeText(this, "Looking for BetterLink on your network…", Toast.LENGTH_SHORT).show();
        new Thread(() -> {
            List<Net.Pc> found = Net.discover(this);
            runOnUiThread(() -> {
                if (isFinishing() || isDestroyed()) return; // left the app while it was looking
                if (found.size() < 2) { showPairForm(found.isEmpty() ? null : found.get(0)); return; }
                String[] names = new String[found.size()];
                for (int i = 0; i < names.length; i++) names[i] = found.get(i).name + "  (" + found.get(i).host + ")";
                new AlertDialog.Builder(this).setTitle("Which PC?")
                        .setItems(names, (d, i) -> showPairForm(found.get(i)))
                        .setNegativeButton("Cancel", null).show();
            });
        }).start();
    }

    private void showPairForm(Net.Pc pcFound) {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        box.setPadding(pad, pad / 2, pad, 0);
        TextView info = new TextView(this);
        info.setText(pcFound != null
                ? "Found " + pcFound.name + ". On the PC open BetterLink → Phones and enter the 6-digit code shown there."
                : "No PC found automatically. Make sure BetterLink runs on the PC and both are on the same Wi-Fi, or type the PC's IP address.");
        box.addView(info);
        EditText host = new EditText(this);
        host.setHint("PC address (e.g. 192.168.1.20)");
        host.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        if (pcFound != null) host.setText(pcFound.host);
        box.addView(host);
        EditText code = new EditText(this);
        code.setHint("Pairing code");
        code.setInputType(InputType.TYPE_CLASS_NUMBER);
        box.addView(code);

        AlertDialog dlg = new AlertDialog.Builder(this)
                .setTitle("Pair with PC")
                .setView(box)
                .setPositiveButton("Pair", null)
                .setNegativeButton("Cancel", null)
                .show();
        // own listener, so the form stays open when something is missing
        dlg.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
            java.util.regex.Matcher m = java.util.regex.Pattern.compile("(?:https?://)?([A-Za-z0-9._-]+)(?::([0-9]{1,5}))?/?").matcher(host.getText().toString().trim());
            if (!m.matches()) { host.setError("Enter the PC's address, e.g. 192.168.1.20"); host.requestFocus(); return; }
            String c = code.getText().toString().replaceAll("[^0-9]", "");
            if (c.length() != 6) { code.setError("Enter the 6-digit code from the PC"); code.requestFocus(); return; }
            String h = m.group(1);
            int port = m.group(2) != null ? Integer.parseInt(m.group(2)) : pcFound != null ? pcFound.port : Net.DEFAULT_PORT;
            dlg.dismiss();
            new Thread(() -> doPair(h, port, c)).start();
        });
    }

    /** Lets the PC recognise this phone when it pairs again, without sending the token itself. */
    static String tokenHash(String token) {
        if (token == null || token.isEmpty()) return "";
        try {
            byte[] h = java.security.MessageDigest.getInstance("SHA-256").digest(token.getBytes("UTF-8"));
            StringBuilder sb = new StringBuilder();
            for (byte b : h) sb.append(String.format("%02x", b));
            return sb.toString();
        } catch (Exception e) { return ""; }
    }

    private void doPair(String host, int port, String code) {
        String msg;
        try {
            Net.seenFp = "";
            Net.Resp r = Net.request("https://" + host + ":" + port + "/pair", "POST", null, new byte[0], 8000,
                    new String[]{"X-Code", code, "X-Token-Hash", tokenHash(sp.getString("token", ""))}, true);
            String fp = Net.seenFp;
            if (r.code == 200) {
                String[] a = r.body.split("\n");
                if (fp.isEmpty() || (a.length > 3 && !a[3].trim().equalsIgnoreCase(fp)))
                    throw new java.io.IOException("certificate mismatch — someone may be intercepting; pair over USB");
                if (a.length < 3) throw new java.io.IOException("unexpected answer");
                SharedPreferences.Editor e = sp.edit();
                if (!a[0].equals(sp.getString("token", "")) || !a[1].equals(sp.getString("pcId", ""))) Jobs.forgetRelayProgress(this, e);
                e.putString("token", a[0]).putString("pcId", a[1]).putString("pcName", a[2]).putString("fp", fp)
                        .putString("host", host).putInt("port", port).putBoolean("clean", false)
                        .putString("status", "Paired with " + a[2]).apply();
                Jobs.scheduleAll(this);
                Jobs.now(this);
                msg = "Paired with " + a[2];
            } else msg = r.code == 403 ? "Wrong or expired code" : "PC answered " + r.code;
        } catch (Exception e) {
            msg = "Couldn't reach the PC: " + e.getMessage();
        }
        final String m = msg;
        runOnUiThread(() -> Toast.makeText(this, m, Toast.LENGTH_LONG).show());
    }
}
