package com.fluxbrake.monitor;

import android.content.Context;
import android.content.SharedPreferences;
import org.json.JSONArray;
import org.json.JSONObject;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;

public final class HostStore {
    private static final String PREF = "fluxbrake_hosts";
    private static final String KEY_LIST = "hosts_json";
    private static final String KEY_ACTIVE = "active_id";

    private final SharedPreferences sp;

    public HostStore(Context ctx) {
        sp = ctx.getSharedPreferences(PREF, Context.MODE_PRIVATE);
    }

    public List<Models.ServerHost> loadHosts() {
        List<Models.ServerHost> list = new ArrayList<>();
        try {
            String raw = sp.getString(KEY_LIST, "");
            if (raw != null && !raw.isEmpty()) {
                JSONArray arr = new JSONArray(raw);
                for (int i = 0; i < arr.length(); i++) {
                    JSONObject o = arr.getJSONObject(i);
                    list.add(new Models.ServerHost(
                            o.optString("id", UUID.randomUUID().toString()),
                            o.optString("name", "FluxBrake"),
                            o.optString("baseUrl", "http://192.168.1.100:19820"),
                            o.optString("token", "")
                    ));
                }
            }
        } catch (Exception ignored) {}
        return list;
    }

    public void saveHosts(List<Models.ServerHost> list) {
        try {
            JSONArray arr = new JSONArray();
            for (Models.ServerHost h : list) {
                JSONObject o = new JSONObject();
                o.put("id", h.id);
                o.put("name", h.name);
                o.put("baseUrl", h.baseUrl);
                o.put("token", h.token);
                arr.put(o);
            }
            sp.edit().putString(KEY_LIST, arr.toString()).apply();
        } catch (Exception ignored) {}
    }

    public String getActiveId() {
        return sp.getString(KEY_ACTIVE, "");
    }

    public void setActiveId(String id) {
        sp.edit().putString(KEY_ACTIVE, id == null ? "" : id).apply();
    }

    public static String normalizeBaseUrl(String raw) {
        String s = raw == null ? "" : raw.trim();
        if (s.isEmpty()) return "";
        if (!s.startsWith("http://") && !s.startsWith("https://")) {
            s = "http://" + s;
        }
        while (s.endsWith("/")) {
            s = s.substring(0, s.length() - 1);
        }
        return s;
    }
}
