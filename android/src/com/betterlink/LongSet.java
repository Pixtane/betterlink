package com.betterlink;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.Arrays;

/** Compact persisted set of 64-bit file keys (sorted long[] + small append buffer). ~8 bytes per file. */
final class LongSet {
    private long[] sorted = new long[0];
    private long[] extra = new long[64];
    private int extraN;
    private final File file;

    LongSet(File f) { this(f, false); }

    /** startEmpty: ignore what's in the file; save() then replaces it. */
    LongSet(File f, boolean startEmpty) {
        file = f;
        if (startEmpty || !f.exists()) return;
        try (DataInputStream in = new DataInputStream(new BufferedInputStream(new FileInputStream(f)))) {
            int n = in.readInt();
            if (n < 0 || n > f.length() / 8) throw new IOException("damaged");
            long[] a = new long[n];
            for (int i = 0; i < n; i++) a[i] = in.readLong();
            sorted = a;
        } catch (IOException e) {
            sorted = new long[0];
        }
    }

    boolean contains(long k) {
        if (Arrays.binarySearch(sorted, k) >= 0) return true;
        for (int i = 0; i < extraN; i++) if (extra[i] == k) return true;
        return false;
    }

    void add(long k) {
        if (contains(k)) return;
        if (extraN == extra.length) merge();
        extra[extraN++] = k;
    }

    private void merge() {
        if (extraN == 0) return;
        long[] a = Arrays.copyOf(sorted, sorted.length + extraN);
        System.arraycopy(extra, 0, a, sorted.length, extraN);
        Arrays.sort(a);
        sorted = a;
        extraN = 0;
    }

    int size() { return sorted.length + extraN; }

    void save() {
        merge();
        File tmp = new File(file.getPath() + ".tmp");
        try (DataOutputStream out = new DataOutputStream(new BufferedOutputStream(new FileOutputStream(tmp)))) {
            out.writeInt(sorted.length);
            for (long v : sorted) out.writeLong(v);
        } catch (IOException e) {
            return;
        }
        //noinspection ResultOfMethodCallIgnored
        tmp.renameTo(file);
    }
}
