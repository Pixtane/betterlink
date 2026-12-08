package com.betterlink;

import android.content.ContentResolver;
import android.content.Context;
import android.content.SharedPreferences;
import android.database.Cursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.DocumentsContract;
import android.provider.DocumentsContract.Document;
import android.webkit.MimeTypeMap;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.Map;

/**
 * PC → phone: copies the folders the PC shares with this phone into the folder the user picked here
 * (Storage Access Framework tree). One-way, never deletes. Partial files are kept as "*.blpart" and resumed.
 * Runs only over USB / same network, after the phone → PC backup pass.
 */
final class Pull {
    interface Progress { void update(String line, int pct); boolean stopped(); }

    private final Context ctx;
    private final SharedPreferences sp;
    private final ContentResolver cr;
    private final Uri tree;
    /** docId of a folder → (child name → {docId, size}) — read once per folder per pass. */
    private final Map<String, Map<String, String[]>> children = new HashMap<>();
    private final Map<String, String> dirIds = new HashMap<>();

    Pull(Context c, Uri tree) {
        ctx = c; sp = Jobs.prefs(c); cr = c.getContentResolver(); this.tree = tree;
    }

    static Uri tree(SharedPreferences sp) {
        String t = sp.getString("pushTree", "");
        return t.isEmpty() ? null : Uri.parse(t);
    }

    /** "Pictures/From PC" style label for a picked tree (also used to keep these files out of the phone → PC backup). */
    static String label(Uri tree) {
        String id = DocumentsContract.getTreeDocumentId(tree);
        int i = id.indexOf(':');
        return i >= 0 ? id.substring(i + 1) : id;
    }

    /** Returns number of files copied; -1 if the PC is paused. */
    int run(Net.Pc pc, String token, Progress p) throws IOException {
        String dest = label(tree);
        Net.Resp r = Net.request(pc.base() + "/push/list", "GET", token, null, 60000,
                new String[]{"X-Push-Dest", Net.enc(dest)});
        if (r.code == 503) return -1;
        if (r.code != 200) throw new IOException("PC error " + r.code);

        Map<String, String> have = loadIndex();
        java.util.List<String[]> todo = new java.util.ArrayList<>();
        long total = 0;
        for (String line : r.body.split("\n")) {
            String[] f = line.split("\t");
            if (f.length != 3) continue;
            if ((f[1] + "\t" + f[2]).equals(have.get(f[0]))) continue;
            todo.add(f);
            total += Long.parseLong(f[1]);
        }
        sp.edit().putInt("pullPending", todo.size()).apply();
        if (todo.isEmpty()) return 0;

        String root = DocumentsContract.getTreeDocumentId(tree);
        int done = 0;
        long got = 0;
        for (String[] f : todo) {
            if (p.stopped()) break;
            String rel = f[0];
            long size = Long.parseLong(f[1]);
            p.update("From PC " + (done + 1) + " of " + todo.size(), total == 0 ? 0 : (int) (100 * got / total));
            int slash = rel.lastIndexOf('/');
            String dirId = dir(root, slash < 0 ? "" : rel.substring(0, slash));
            String name = rel.substring(slash + 1);
            if (dirId == null || !fetch(pc, token, rel, dirId, name, size)) continue;
            have.put(rel, f[1] + "\t" + f[2]);
            done++;
            got += size;
            sp.edit().putInt("pullPending", todo.size() - done).apply();
            if (done % 20 == 0) saveIndex(have);
        }
        saveIndex(have);
        return done;
    }

    // ---------------- one file ----------------
    private boolean fetch(Net.Pc pc, String token, String rel, String dirId, String name, long size) throws IOException {
        String partName = name + ".blpart";
        String[] part = child(dirId, partName);
        String partId = part != null ? part[0] : create(dirId, "application/octet-stream", partName);
        if (partId == null) return false;
        long off = part != null ? Long.parseLong(part[1]) : 0;
        if (off > size) off = 0;

        HttpURLConnection c = Net.open(pc.base() + "/push/file", "GET", token, 120000);
        Uri partUri = DocumentsContract.buildDocumentUriUsingTree(tree, partId);
        try {
            c.setRequestProperty("X-Path", Net.enc(rel));
            c.setRequestProperty("X-Offset", String.valueOf(off));
            int code = c.getResponseCode();
            if (code == 404) return false;              // gone from the PC meanwhile
            if (code != 200) throw new IOException("PC error " + code);
            try (ParcelFileDescriptor pfd = cr.openFileDescriptor(partUri, off > 0 ? "wa" : "wt");
                 InputStream in = c.getInputStream()) {
                if (pfd == null) return false;
                try (FileOutputStream out = new FileOutputStream(pfd.getFileDescriptor())) {
                    byte[] buf = new byte[128 * 1024];
                    int n;
                    while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
                    out.getFD().sync();
                }
            }
        } finally {
            c.disconnect();
        }
        // complete → replace any older copy and give it its real name
        String[] old = child(dirId, name);
        if (old != null) DocumentsContract.deleteDocument(cr, DocumentsContract.buildDocumentUriUsingTree(tree, old[0]));
        Uri renamed = DocumentsContract.renameDocument(cr, partUri, name);
        Map<String, String[]> kids = children.get(dirId);
        if (kids != null) {
            kids.remove(partName);
            kids.put(name, new String[]{renamed != null ? DocumentsContract.getDocumentId(renamed) : partId, String.valueOf(size)});
        }
        return true;
    }

    // ---------------- folders inside the picked tree ----------------
    private String dir(String root, String relDir) {
        if (relDir.isEmpty()) return root;
        String id = dirIds.get(relDir);
        if (id != null) return id;
        int slash = relDir.lastIndexOf('/');
        String parent = dir(root, slash < 0 ? "" : relDir.substring(0, slash));
        if (parent == null) return null;
        String name = relDir.substring(slash + 1);
        String[] c = child(parent, name);
        id = c != null ? c[0] : create(parent, Document.MIME_TYPE_DIR, name);
        if (id != null) dirIds.put(relDir, id);
        return id;
    }

    private String[] child(String parentId, String name) {
        Map<String, String[]> kids = children.get(parentId);
        if (kids == null) {
            kids = new HashMap<>();
            Uri u = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parentId);
            try (Cursor c = cr.query(u, new String[]{Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME, Document.COLUMN_SIZE}, null, null, null)) {
                while (c != null && c.moveToNext()) kids.put(c.getString(1), new String[]{c.getString(0), String.valueOf(c.getLong(2))});
            } catch (Exception ignored) { }
            children.put(parentId, kids);
        }
        return kids.get(name);
    }

    private String create(String parentId, String mime, String name) {
        try {
            if (!Document.MIME_TYPE_DIR.equals(mime) && !name.endsWith(".blpart")) {
                String ext = MimeTypeMap.getFileExtensionFromUrl(name);
                String m = ext == null ? null : MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext.toLowerCase());
                if (m != null) mime = m;
            }
            Uri u = DocumentsContract.createDocument(cr, DocumentsContract.buildDocumentUriUsingTree(tree, parentId), mime, name);
            if (u == null) return null;
            String id = DocumentsContract.getDocumentId(u);
            Map<String, String[]> kids = children.get(parentId);
            if (kids != null) kids.put(name, new String[]{id, "0"});
            return id;
        } catch (Exception e) {
            return null;
        }
    }

    // ---------------- what we already copied: rel → "size\tmtime" ----------------
    private File indexFile() { return new File(ctx.getFilesDir(), "pulled-" + sp.getString("pcId", "x") + ".tsv"); }

    private Map<String, String> loadIndex() {
        Map<String, String> m = new HashMap<>();
        // a different destination folder starts fresh
        if (!tree.toString().equals(sp.getString("pulledTree", ""))) return m;
        try (java.io.BufferedReader r = new java.io.BufferedReader(new java.io.InputStreamReader(new java.io.FileInputStream(indexFile()), StandardCharsets.UTF_8))) {
            String line;
            while ((line = r.readLine()) != null) {
                int i = line.indexOf('\t');
                if (i > 0) m.put(line.substring(0, i), line.substring(i + 1));
            }
        } catch (IOException ignored) { }
        return m;
    }

    private void saveIndex(Map<String, String> m) {
        StringBuilder sb = new StringBuilder();
        for (Map.Entry<String, String> e : m.entrySet()) sb.append(e.getKey()).append('\t').append(e.getValue()).append('\n');
        try (FileOutputStream o = new FileOutputStream(indexFile())) {
            o.write(sb.toString().getBytes(StandardCharsets.UTF_8));
        } catch (IOException ignored) { }
        sp.edit().putString("pulledTree", tree.toString()).putInt("pulledFiles", m.size()).apply();
    }
}
