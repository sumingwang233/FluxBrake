package com.fluxbrake.monitor;

import java.util.ArrayList;
import java.util.List;

public final class Models {
    public static final class ServerHost {
        public String id;
        public String name;
        public String baseUrl;
        public String token;

        public ServerHost(String id, String name, String baseUrl, String token) {
            this.id = id;
            this.name = name;
            this.baseUrl = baseUrl;
            this.token = token == null ? "" : token;
        }
    }

    public static final class StatusSnapshot {
        public boolean isEncoding;
        public boolean isPaused;
        public String executionMode = "";
        public double overallPercent;
        public int finished;
        public int total;
        public int ok;
        public int skipped;
        public int failed;
        public String statusText = "";
        public long totalInputBytes;
        public long totalOutputBytes;
        public long savedBytes;
        public double sizeDeltaPercent;
        public boolean sizeIsSmaller = true;
        public double diskFreeGb;
        public String diskRoot = "";
        public double diskThresholdGb = 2.0;
        public boolean diskGuardEnabled = true;
        public String gpuBanner = "";
        public List<String> activeNodes = new ArrayList<>();
    }

    public static final class QueueEntry {
        public String id = "";
        public String fileName = "";
        public String state = "";
        public String status = "";
        public double progress;
        public String speedInfo = "";
        public long inputBytes;
        public long outputBytes;
        public String sizeDeltaBadge = "";
        public String assignedNode = "";
        public boolean isSelected = true;
        public String errorMessage = "";
    }

    public static String formatBytes(long bytes) {
        if (bytes <= 0) return "0 B";
        String[] units = {"B", "KB", "MB", "GB", "TB"};
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.length - 1) {
            v /= 1024.0;
            i++;
        }
        return i == 0 ? String.format("%d B", bytes) : String.format("%.1f %s", v, units[i]);
    }
}
