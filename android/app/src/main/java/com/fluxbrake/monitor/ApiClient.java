package com.fluxbrake.monitor;

import org.json.JSONArray;
import org.json.JSONObject;
import java.io.BufferedReader;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

public final class ApiClient {
    public static String request(Models.ServerHost host, String method, String path, String jsonBody) throws Exception {
        String base = HostStore.normalizeBaseUrl(host.baseUrl);
        URL url = new URL(base + path);
        HttpURLConnection conn = (HttpURLConnection) url.openConnection();
        conn.setConnectTimeout(4500);
        conn.setReadTimeout(6000);
        conn.setRequestMethod(method);
        if (host.token != null && !host.token.trim().isEmpty()) {
            String tok = host.token.trim();
            conn.setRequestProperty("Authorization", "Bearer " + tok);
            conn.setRequestProperty("X-FluxBrake-Token", tok);
        }
        if (jsonBody != null && !jsonBody.isEmpty()) {
            conn.setDoOutput(true);
            conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
            try (OutputStream os = conn.getOutputStream()) {
                os.write(jsonBody.getBytes(StandardCharsets.UTF_8));
            }
        }
        int code = conn.getResponseCode();
        InputStream is = (code >= 200 && code < 400) ? conn.getInputStream() : conn.getErrorStream();
        StringBuilder sb = new StringBuilder();
        if (is != null) {
            try (BufferedReader br = new BufferedReader(new InputStreamReader(is, StandardCharsets.UTF_8))) {
                String line;
                while ((line = br.readLine()) != null) {
                    sb.append(line).append('\n');
                }
            }
        }
        conn.disconnect();
        if (code < 200 || code >= 300) {
            throw new RuntimeException("HTTP " + code + (sb.length() > 0 ? ": " + sb.toString().trim() : ""));
        }
        return sb.toString();
    }

    public static String testHealth(Models.ServerHost host) throws Exception {
        String body = request(host, "GET", "/api/v1/health", null);
        JSONObject o = new JSONObject(body);
        return o.optString("hostName", host.name) + " · " + o.optString("platform", "node") + " v" + o.optString("version", "");
    }

    public static Models.StatusSnapshot fetchStatus(Models.ServerHost host) throws Exception {
        JSONObject o = new JSONObject(request(host, "GET", "/api/v1/status", null));
        Models.StatusSnapshot s = new Models.StatusSnapshot();
        s.isEncoding = o.optBoolean("isEncoding");
        s.isPaused = o.optBoolean("isPaused");
        s.executionMode = o.optString("executionMode");
        s.overallPercent = o.optDouble("overallPercent");
        s.finished = o.optInt("finished");
        s.total = o.optInt("total");
        s.ok = o.optInt("ok");
        s.skipped = o.optInt("skipped");
        s.failed = o.optInt("failed");
        s.statusText = o.optString("statusText");
        s.totalInputBytes = o.optLong("totalInputBytes");
        s.totalOutputBytes = o.optLong("totalOutputBytes");
        s.savedBytes = o.optLong("savedBytes");
        s.sizeDeltaPercent = o.optDouble("sizeDeltaPercent");
        s.sizeIsSmaller = o.optBoolean("sizeIsSmaller", true);
        s.diskFreeGb = o.optDouble("diskFreeGb");
        s.diskRoot = o.optString("diskRoot");
        s.diskThresholdGb = o.optDouble("diskThresholdGb", 2.0);
        s.diskGuardEnabled = o.optBoolean("diskGuardEnabled", true);
        s.gpuBanner = o.optString("gpuBanner");
        JSONArray nodes = o.optJSONArray("activeNodes");
        if (nodes != null) {
            for (int i = 0; i < nodes.length(); i++) {
                s.activeNodes.add(nodes.optString(i));
            }
        }
        return s;
    }

    public static List<Models.QueueEntry> fetchQueue(Models.ServerHost host) throws Exception {
        JSONArray arr = new JSONArray(request(host, "GET", "/api/v1/queue", null));
        List<Models.QueueEntry> list = new ArrayList<>();
        for (int i = 0; i < arr.length(); i++) {
            JSONObject o = arr.getJSONObject(i);
            Models.QueueEntry e = new Models.QueueEntry();
            e.id = o.optString("id");
            e.fileName = o.optString("fileName");
            e.state = o.optString("state");
            e.status = o.optString("status");
            e.progress = o.optDouble("progress");
            e.speedInfo = o.optString("speedInfo");
            e.inputBytes = o.optLong("inputBytes");
            e.outputBytes = o.optLong("outputBytes");
            e.sizeDeltaBadge = o.optString("sizeDeltaBadge");
            e.assignedNode = o.optString("assignedNode");
            e.isSelected = o.optBoolean("isSelected", true);
            e.errorMessage = o.optString("errorMessage");
            list.add(e);
        }
        return list;
    }

    public static List<String> fetchLogs(Models.ServerHost host, int tail) throws Exception {
        JSONObject o = new JSONObject(request(host, "GET", "/api/v1/logs?tail=" + tail, null));
        JSONArray arr = o.optJSONArray("lines");
        List<String> lines = new ArrayList<>();
        if (arr != null) {
            for (int i = 0; i < arr.length(); i++) {
                lines.add(arr.optString(i));
            }
        }
        return lines;
    }

    public static void control(Models.ServerHost host, String action) throws Exception {
        request(host, "POST", "/api/v1/control/" + action, "{}");
    }

    public static void queueItemAction(Models.ServerHost host, String endpoint, String id) throws Exception {
        JSONObject body = new JSONObject();
        body.put("id", id);
        request(host, "POST", "/api/v1/queue/" + endpoint, body.toString());
    }
}
