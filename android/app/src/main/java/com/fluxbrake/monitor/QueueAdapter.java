package com.fluxbrake.monitor;

import android.content.Context;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.BaseAdapter;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.TextView;
import java.util.ArrayList;
import java.util.List;

public final class QueueAdapter extends BaseAdapter {
    private final Context ctx;
    private final List<Models.QueueEntry> items = new ArrayList<>();

    public QueueAdapter(Context ctx) {
        this.ctx = ctx;
    }

    public void setItems(List<Models.QueueEntry> data) {
        items.clear();
        if (data != null) items.addAll(data);
        notifyDataSetChanged();
    }

    @Override
    public int getCount() { return items.size(); }

    @Override
    public Models.QueueEntry getItem(int position) { return items.get(position); }

    @Override
    public long getItemId(int position) { return position; }

    private int dp(int v) {
        return Math.round(v * ctx.getResources().getDisplayMetrics().density);
    }

    private GradientDrawable roundBox(int bgColor, int strokeColor, int radiusDp) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(bgColor);
        d.setCornerRadius(dp(radiusDp));
        if (strokeColor != 0) d.setStroke(dp(1), strokeColor);
        return d;
    }

    @Override
    public View getView(int position, View convertView, ViewGroup parent) {
        Models.QueueEntry e = items.get(position);
        LinearLayout card = new LinearLayout(ctx);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setPadding(dp(12), dp(10), dp(12), dp(10));
        boolean isFailed = "Failed".equalsIgnoreCase(e.state);
        card.setBackground(roundBox(Color.parseColor("#162033"), isFailed ? Color.parseColor("#7F1D1D") : Color.parseColor("#243248"), 10));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        card.setLayoutParams(lp);

        LinearLayout topRow = new LinearLayout(ctx);
        topRow.setOrientation(LinearLayout.HORIZONTAL);
        topRow.setGravity(Gravity.CENTER_VERTICAL);

        TextView nameTv = new TextView(ctx);
        nameTv.setText((e.isSelected ? "" : "[未选] ") + e.fileName);
        nameTv.setTextSize(14);
        nameTv.setSingleLine(true);
        nameTv.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
        nameTv.setTextColor(isFailed ? Color.parseColor("#F87171") : Color.parseColor("#E2E8F0"));
        if (isFailed) nameTv.setTypeface(null, Typeface.BOLD);
        topRow.addView(nameTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        TextView statusTv = new TextView(ctx);
        statusTv.setText(e.status == null || e.status.isEmpty() ? e.state : e.status);
        statusTv.setTextSize(11);
        statusTv.setPadding(dp(7), dp(2), dp(7), dp(2));
        statusTv.setTextColor(isFailed ? Color.parseColor("#FCA5A5") : Color.parseColor("#38BDF8"));
        statusTv.setBackground(roundBox(isFailed ? Color.parseColor("#33EF4444") : Color.parseColor("#220EA5E9"), 0, 99));
        topRow.addView(statusTv);
        card.addView(topRow);

        ProgressBar pb = new ProgressBar(ctx, null, android.R.attr.progressBarStyleHorizontal);
        pb.setMax(100);
        pb.setProgress((int) Math.round(Math.max(0, Math.min(100, e.progress))));
        LinearLayout.LayoutParams pblp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(6));
        pblp.topMargin = dp(7);
        pblp.bottomMargin = dp(6);
        card.addView(pb, pblp);

        LinearLayout metaRow = new LinearLayout(ctx);
        metaRow.setOrientation(LinearLayout.HORIZONTAL);
        metaRow.setGravity(Gravity.CENTER_VERTICAL);

        TextView leftMeta = new TextView(ctx);
        StringBuilder mb = new StringBuilder();
        mb.append(String.format("%.0f%%", e.progress));
        if (e.speedInfo != null && !e.speedInfo.isEmpty()) mb.append(" · ").append(e.speedInfo);
        if (e.assignedNode != null && !e.assignedNode.isEmpty()) mb.append(" · ").append(e.assignedNode);
        leftMeta.setText(mb.toString());
        leftMeta.setTextSize(11.5f);
        leftMeta.setTextColor(Color.parseColor("#94A3B8"));
        metaRow.addView(leftMeta, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        if (e.sizeDeltaBadge != null && !e.sizeDeltaBadge.isEmpty()) {
            boolean grew = e.sizeDeltaBadge.startsWith("+");
            TextView szTv = new TextView(ctx);
            szTv.setText(e.sizeDeltaBadge);
            szTv.setTextSize(11);
            szTv.setTypeface(null, Typeface.BOLD);
            szTv.setPadding(dp(6), dp(1), dp(6), dp(1));
            szTv.setTextColor(grew ? Color.parseColor("#FBBF24") : Color.parseColor("#34D399"));
            szTv.setBackground(roundBox(grew ? Color.parseColor("#26F59E0B") : Color.parseColor("#2610B981"), 0, 6));
            metaRow.addView(szTv);
        }
        card.addView(metaRow);

        if (isFailed && e.errorMessage != null && !e.errorMessage.isEmpty()) {
            TextView errTv = new TextView(ctx);
            errTv.setText(e.errorMessage);
            errTv.setTextSize(11);
            errTv.setMaxLines(2);
            errTv.setTextColor(Color.parseColor("#FCA5A5"));
            LinearLayout.LayoutParams elp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            elp.topMargin = dp(4);
            card.addView(errTv, elp);
        }

        LinearLayout wrap = new LinearLayout(ctx);
        wrap.setPadding(0, 0, 0, dp(8));
        wrap.addView(card);
        return wrap;
    }
}
