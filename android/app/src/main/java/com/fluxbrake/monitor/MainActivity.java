package com.fluxbrake.monitor;

import android.app.Activity;
import android.app.AlertDialog;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import java.util.ArrayList;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private HostStore hostStore;
    private List<Models.ServerHost> hosts = new ArrayList<>();
    private Models.ServerHost activeHost;
    private QueueAdapter adapter;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private boolean polling;

    private TextView tvHostTitle;
    private TextView tvConnDot;
    private TextView tvGpu;
    private TextView tvDisk;
    private TextView tvStatus;
    private TextView tvSize;
    private TextView tvCounts;
    private ProgressBar pbOverall;

    private final Runnable pollTask = new Runnable() {
        @Override
        public void run() {
            if (!polling) return;
            fetchOnce();
            ui.postDelayed(this, 1600);
        }
    };

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    private GradientDrawable roundBox(int bg, int stroke, int rad) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(bg);
        d.setCornerRadius(dp(rad));
        if (stroke != 0) d.setStroke(dp(1), stroke);
        return d;
    }

    private Button makeBtn(String text, int bgColor, View.OnClickListener listener) {
        Button b = new Button(this);
        b.setText(text);
        b.setAllCaps(false);
        b.setTextSize(12);
        b.setTextColor(Color.WHITE);
        b.setTypeface(null, Typeface.BOLD);
        b.setBackground(roundBox(bgColor, 0, 8));
        b.setPadding(dp(10), dp(6), dp(10), dp(6));
        b.setOnClickListener(listener);
        return b;
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        hostStore = new HostStore(this);
        hosts = hostStore.loadHosts();
        String activeId = hostStore.getActiveId();
        for (Models.ServerHost h : hosts) {
            if (h.id.equals(activeId)) { activeHost = h; break; }
        }
        if (activeHost == null && !hosts.isEmpty()) activeHost = hosts.get(0);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(Color.parseColor("#0B1220"));
        root.setPadding(dp(14), dp(14), dp(14), dp(10));

        // Top Bar
        LinearLayout topBar = new LinearLayout(this);
        topBar.setOrientation(LinearLayout.HORIZONTAL);
        topBar.setGravity(Gravity.CENTER_VERTICAL);

        tvConnDot = new TextView(this);
        tvConnDot.setText("●");
        tvConnDot.setTextSize(14);
        tvConnDot.setTextColor(Color.parseColor("#64748B"));
        tvConnDot.setPadding(0, 0, dp(6), 0);
        topBar.addView(tvConnDot);

        tvHostTitle = new TextView(this);
        tvHostTitle.setText(activeHost == null ? "未添加节点" : activeHost.name);
        tvHostTitle.setTextSize(16);
        tvHostTitle.setTypeface(null, Typeface.BOLD);
        tvHostTitle.setTextColor(Color.parseColor("#F1F5F9"));
        topBar.addView(tvHostTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        Button btnLogs = makeBtn(getString(R.string.btn_logs), Color.parseColor("#334155"), v -> showLogsDialog());
        LinearLayout.LayoutParams logLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(34));
        logLp.rightMargin = dp(6);
        topBar.addView(btnLogs, logLp);

        Button btnServers = makeBtn(getString(R.string.btn_servers), Color.parseColor("#0284C7"), v -> showServerManagerDialog());
        topBar.addView(btnServers, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(34)));
        root.addView(topBar);

        // Status Card
        LinearLayout card = new LinearLayout(this);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setBackground(roundBox(Color.parseColor("#131D31"), Color.parseColor("#243248"), 12));
        card.setPadding(dp(12), dp(12), dp(12), dp(12));
        LinearLayout.LayoutParams cardLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        cardLp.topMargin = dp(10);
        cardLp.bottomMargin = dp(10);

        LinearLayout badgeRow = new LinearLayout(this);
        badgeRow.setOrientation(LinearLayout.HORIZONTAL);
        badgeRow.setGravity(Gravity.CENTER_VERTICAL);
        tvGpu = new TextView(this);
        tvGpu.setText("-");
        tvGpu.setTextSize(11.5f);
        tvGpu.setTextColor(Color.parseColor("#38BDF8"));
        badgeRow.addView(tvGpu, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        tvDisk = new TextView(this);
        tvDisk.setText("磁盘 -");
        tvDisk.setTextSize(11);
        tvDisk.setPadding(dp(8), dp(2), dp(8), dp(2));
        tvDisk.setTextColor(Color.parseColor("#34D399"));
        tvDisk.setBackground(roundBox(Color.parseColor("#2210B981"), 0, 99));
        badgeRow.addView(tvDisk);
        card.addView(badgeRow);

        tvStatus = new TextView(this);
        tvStatus.setText(activeHost == null ? "点击右上角「切换节点」添加 Windows / Mac / 飞牛 NAS 地址" : getString(R.string.lbl_connecting));
        tvStatus.setTextSize(13);
        tvStatus.setTextColor(Color.parseColor("#E2E8F0"));
        LinearLayout.LayoutParams stLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        stLp.topMargin = dp(6);
        card.addView(tvStatus, stLp);

        tvSize = new TextView(this);
        tvSize.setTextSize(12);
        tvSize.setVisibility(View.GONE);
        LinearLayout.LayoutParams szLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        szLp.topMargin = dp(4);
        card.addView(tvSize, szLp);

        pbOverall = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        pbOverall.setMax(100);
        LinearLayout.LayoutParams pbLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(8));
        pbLp.topMargin = dp(8);
        pbLp.bottomMargin = dp(4);
        card.addView(pbOverall, pbLp);

        tvCounts = new TextView(this);
        tvCounts.setText("0 / 0");
        tvCounts.setTextSize(11.5f);
        tvCounts.setTextColor(Color.parseColor("#94A3B8"));
        card.addView(tvCounts);

        // Action Buttons Row 1
        LinearLayout ctlRow1 = new LinearLayout(this);
        ctlRow1.setOrientation(LinearLayout.HORIZONTAL);
        LinearLayout.LayoutParams r1Lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        r1Lp.topMargin = dp(10);
        ctlRow1.addView(makeBtn(getString(R.string.btn_start), Color.parseColor("#059669"), v -> sendControl("start")), weightBtnLp(true));
        ctlRow1.addView(makeBtn(getString(R.string.btn_pause), Color.parseColor("#D97706"), v -> sendControl("pause")), weightBtnLp(true));
        ctlRow1.addView(makeBtn(getString(R.string.btn_resume), Color.parseColor("#0284C7"), v -> sendControl("resume")), weightBtnLp(true));
        ctlRow1.addView(makeBtn(getString(R.string.btn_stop), Color.parseColor("#DC2626"), v -> sendControl("stop")), weightBtnLp(false));
        card.addView(ctlRow1, r1Lp);

        // Action Buttons Row 2
        LinearLayout ctlRow2 = new LinearLayout(this);
        ctlRow2.setOrientation(LinearLayout.HORIZONTAL);
        LinearLayout.LayoutParams r2Lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        r2Lp.topMargin = dp(6);
        ctlRow2.addView(makeBtn(getString(R.string.btn_retry), Color.parseColor("#334155"), v -> sendControl("retry-failed")), weightBtnLp(true));
        ctlRow2.addView(makeBtn(getString(R.string.btn_clear), Color.parseColor("#334155"), v -> sendControl("clear-done")), weightBtnLp(false));
        card.addView(ctlRow2, r2Lp);

        root.addView(card, cardLp);

        // Queue header
        TextView qHeader = new TextView(this);
        qHeader.setText(getString(R.string.lbl_queue));
        qHeader.setTextSize(13);
        qHeader.setTypeface(null, Typeface.BOLD);
        qHeader.setTextColor(Color.parseColor("#CBD5E1"));
        qHeader.setPadding(dp(2), 0, 0, dp(6));
        root.addView(qHeader);

        // Queue List
        ListView listView = new ListView(this);
        listView.setDivider(null);
        listView.setDividerHeight(0);
        adapter = new QueueAdapter(this);
        listView.setAdapter(adapter);
        listView.setOnItemClickListener((parent, view, pos, id) -> showItemDialog(adapter.getItem(pos)));
        root.addView(listView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        setContentView(root);
        if (activeHost == null) {
            ui.postDelayed(this::showAddHostDialog, 300);
        }
    }

    private LinearLayout.LayoutParams weightBtnLp(boolean gapRight) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, dp(34), 1f);
        if (gapRight) lp.rightMargin = dp(6);
        return lp;
    }

    @Override
    protected void onResume() {
        super.onResume();
        polling = true;
        ui.post(pollTask);
    }

    @Override
    protected void onPause() {
        super.onPause();
        polling = false;
        ui.removeCallbacks(pollTask);
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        io.shutdownNow();
    }

    private void fetchOnce() {
        final Models.ServerHost h = activeHost;
        if (h == null) return;
        io.execute(() -> {
            try {
                Models.StatusSnapshot s = ApiClient.fetchStatus(h);
                List<Models.QueueEntry> q = ApiClient.fetchQueue(h);
                ui.post(() -> {
                    tvConnDot.setTextColor(Color.parseColor("#10B981"));
                    tvGpu.setText(s.gpuBanner == null || s.gpuBanner.isEmpty() ? h.name : s.gpuBanner);
                    boolean lowDisk = s.diskGuardEnabled && s.diskFreeGb > 0 && s.diskFreeGb < s.diskThresholdGb;
                    tvDisk.setText(String.format("磁盘 %s %.1f GB", s.diskRoot, s.diskFreeGb));
                    tvDisk.setTextColor(lowDisk ? Color.parseColor("#F87171") : Color.parseColor("#34D399"));
                    tvDisk.setBackground(roundBox(lowDisk ? Color.parseColor("#33EF4444") : Color.parseColor("#2210B981"), 0, 99));
                    tvStatus.setText(s.statusText);
                    pbOverall.setProgress((int) Math.round(s.overallPercent));
                    tvCounts.setText(String.format("%d / %d · %.1f%% · 成功 %d · 跳过 %d · 失败 %d",
                            s.finished, s.total, s.overallPercent, s.ok, s.skipped, s.failed));
                    if (s.totalInputBytes > 0) {
                        tvSize.setVisibility(View.VISIBLE);
                        tvSize.setTextColor(s.sizeIsSmaller ? Color.parseColor("#34D399") : Color.parseColor("#FBBF24"));
                        tvSize.setText(String.format("总体积 %s → %s (%s%.1f%%)",
                                Models.formatBytes(s.totalInputBytes),
                                Models.formatBytes(s.totalOutputBytes),
                                s.sizeIsSmaller ? "" : "+",
                                s.sizeDeltaPercent));
                    } else {
                        tvSize.setVisibility(View.GONE);
                    }
                    adapter.setItems(q);
                });
            } catch (Exception ex) {
                ui.post(() -> {
                    tvConnDot.setTextColor(Color.parseColor("#EF4444"));
                    tvStatus.setText(getString(R.string.lbl_disconnected) + "：" + ex.getMessage());
                });
            }
        });
    }

    private void sendControl(String action) {
        final Models.ServerHost h = activeHost;
        if (h == null) return;
        io.execute(() -> {
            try {
                ApiClient.control(h, action);
                fetchOnce();
            } catch (Exception ex) {
                ui.post(() -> Toast.makeText(this, "操作失败：" + ex.getMessage(), Toast.LENGTH_SHORT).show());
            }
        });
    }

    private void showItemDialog(Models.QueueEntry entry) {
        String msg = "状态：" + entry.status + "\n进度：" + String.format("%.1f%%", entry.progress)
                + (entry.assignedNode.isEmpty() ? "" : "\n节点：" + entry.assignedNode)
                + (entry.errorMessage.isEmpty() ? "" : "\n错误：" + entry.errorMessage);
        new AlertDialog.Builder(this)
                .setTitle(entry.fileName)
                .setMessage(msg)
                .setPositiveButton(entry.isSelected ? "取消勾选" : "勾选转码", (d, w) -> {
                    if (activeHost == null) return;
                    io.execute(() -> {
                        try { ApiClient.queueItemAction(activeHost, "toggle", entry.id); fetchOnce(); } catch (Exception ignored) {}
                    });
                })
                .setNegativeButton("移除任务", (d, w) -> {
                    if (activeHost == null) return;
                    io.execute(() -> {
                        try { ApiClient.queueItemAction(activeHost, "remove", entry.id); fetchOnce(); } catch (Exception ignored) {}
                    });
                })
                .setNeutralButton("关闭", null)
                .show();
    }

    private void showLogsDialog() {
        final Models.ServerHost h = activeHost;
        if (h == null) return;
        io.execute(() -> {
            try {
                List<String> lines = ApiClient.fetchLogs(h, 100);
                StringBuilder sb = new StringBuilder();
                for (String l : lines) sb.append(l).append('\n');
                final String content = sb.length() == 0 ? "暂无实时日志" : sb.toString();
                ui.post(() -> {
                    ScrollView sv = new ScrollView(this);
                    TextView tv = new TextView(this);
                    tv.setText(content);
                    tv.setTextSize(11);
                    tv.setTypeface(Typeface.MONOSPACE);
                    tv.setTextColor(Color.parseColor("#CBD5E1"));
                    tv.setPadding(dp(12), dp(10), dp(12), dp(10));
                    sv.addView(tv);
                    new AlertDialog.Builder(this)
                            .setTitle(getString(R.string.btn_logs))
                            .setView(sv)
                            .setPositiveButton("刷新", (d, w) -> showLogsDialog())
                            .setNegativeButton("关闭", null)
                            .show();
                });
            } catch (Exception ex) {
                ui.post(() -> Toast.makeText(this, "读取日志失败：" + ex.getMessage(), Toast.LENGTH_SHORT).show());
            }
        });
    }

    private void showServerManagerDialog() {
        String[] labels = new String[hosts.size()];
        for (int i = 0; i < hosts.size(); i++) {
            labels[i] = hosts.get(i).name + " (" + hosts.get(i).baseUrl + ")";
        }
        new AlertDialog.Builder(this)
                .setTitle("选择或管理 FluxBrake 节点")
                .setItems(labels, (d, which) -> {
                    activeHost = hosts.get(which);
                    hostStore.setActiveId(activeHost.id);
                    tvHostTitle.setText(activeHost.name);
                    fetchOnce();
                })
                .setPositiveButton(getString(R.string.btn_add_server), (d, w) -> showAddHostDialog())
                .setNegativeButton("删除当前", (d, w) -> {
                    if (activeHost != null) {
                        hosts.remove(activeHost);
                        hostStore.saveHosts(hosts);
                        activeHost = hosts.isEmpty() ? null : hosts.get(0);
                        hostStore.setActiveId(activeHost == null ? "" : activeHost.id);
                        tvHostTitle.setText(activeHost == null ? "未添加节点" : activeHost.name);
                    }
                })
                .setNeutralButton("关闭", null)
                .show();
    }

    private void showAddHostDialog() {
        LinearLayout form = new LinearLayout(this);
        form.setOrientation(LinearLayout.VERTICAL);
        form.setPadding(dp(16), dp(12), dp(16), dp(6));

        EditText etName = new EditText(this);
        etName.setHint("节点名称，例如：主力 PC / 飞牛 NAS");
        EditText etUrl = new EditText(this);
        etUrl.setHint("地址，例如：http://192.168.1.100:19820");
        EditText etToken = new EditText(this);
        etToken.setHint("可选 API 口令（未设置留空）");
        form.addView(etName);
        form.addView(etUrl);
        form.addView(etToken);

        new AlertDialog.Builder(this)
                .setTitle("添加 FluxBrake 节点")
                .setView(form)
                .setPositiveButton("测试并保存", (d, w) -> {
                    String name = etName.getText().toString().trim();
                    String url = HostStore.normalizeBaseUrl(etUrl.getText().toString());
                    String tok = etToken.getText().toString().trim();
                    if (url.isEmpty()) {
                        Toast.makeText(this, "请输入地址", Toast.LENGTH_SHORT).show();
                        return;
                    }
                    Models.ServerHost h = new Models.ServerHost(UUID.randomUUID().toString(), name.isEmpty() ? url : name, url, tok);
                    hosts.add(h);
                    hostStore.saveHosts(hosts);
                    activeHost = h;
                    hostStore.setActiveId(h.id);
                    tvHostTitle.setText(h.name);
                    io.execute(() -> {
                        try {
                            String res = ApiClient.testHealth(h);
                            ui.post(() -> Toast.makeText(this, "已连接：" + res, Toast.LENGTH_SHORT).show());
                            fetchOnce();
                        } catch (Exception ex) {
                            ui.post(() -> Toast.makeText(this, "已保存但暂未连通：" + ex.getMessage(), Toast.LENGTH_LONG).show());
                        }
                    });
                })
                .setNegativeButton("取消", null)
                .show();
    }
}
