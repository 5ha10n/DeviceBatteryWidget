using System.Drawing.Drawing2D;

namespace DeviceBatteryWidget;

/// <summary>
/// 残量履歴グラフのウィンドウ。右クリック／トレイメニューの「残量履歴」から開く。
/// 横軸が時間、縦軸が残量%の折れ線グラフで、期間は24時間／7日間／30日間。
/// 機器ごとに色分けし、凡例のチェックで表示・非表示を切り替えられる。
/// 充電中のサンプルには点マーカーを付け、凡例の最新値にも ⚡ を出す。
/// 描画は外部パッケージなしの自前描画。
/// </summary>
internal sealed class HistoryForm : Form
{
    private static readonly Color[] Palette =
    {
        Color.FromArgb(80, 200, 120),   // 緑
        Color.FromArgb(90, 160, 255),   // 青
        Color.FromArgb(255, 170, 60),   // 橙
        Color.FromArgb(240, 110, 170),  // ピンク
        Color.FromArgb(170, 130, 255),  // 紫
        Color.FromArgb(80, 210, 210),   // 水色
        Color.FromArgb(255, 100, 100),  // 赤
        Color.FromArgb(200, 200, 90),   // 黄
        Color.FromArgb(140, 220, 160),
        Color.FromArgb(255, 150, 120),
    };

    private readonly BatteryHistoryStore _store;
    private readonly Panel _chart;
    private readonly FlowLayoutPanel _legend;
    private readonly ToolTip _toolTip = new();
    private readonly System.Windows.Forms.Timer _reloadTimer = new();

    private IReadOnlyList<HistorySample> _samples = Array.Empty<HistorySample>();
    private readonly Dictionary<string, Color> _colors = new();
    private readonly HashSet<string> _hiddenSeries = new();
    private TimeSpan _period = TimeSpan.FromHours(24);

    // ホバー中の点（描画時にマーカーと吹き出しを出す）
    private HistorySample? _hoverSample;
    private Point _hoverPoint;

    public HistoryForm(BatteryHistoryStore store)
    {
        _store = store;

        Text = "残量履歴";
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterScreen;
        // 設計時の基準DPIを明示（設定ウィンドウと同じ理由）。
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(900, 560);
        MinimumSize = new Size(640, 420);
        Font = new Font("Yu Gothic UI", 10f);
        BackColor = Color.FromArgb(24, 24, 30);
        ForeColor = Color.White;

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            Padding = new Padding(12, 8, 12, 4),
        };
        Controls.Add(top);

        top.Controls.Add(MakePeriodButton("24時間", TimeSpan.FromHours(24), true));
        top.Controls.Add(MakePeriodButton("7日間", TimeSpan.FromDays(7), false));
        top.Controls.Add(MakePeriodButton("30日間", TimeSpan.FromDays(30), false));

        var refresh = new Button
        {
            Text = "再読み込み",
            AutoSize = true,
            Margin = new Padding(16, 0, 0, 0),
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White,
        };
        refresh.Click += (_, _) => Reload();
        top.Controls.Add(refresh);

        _legend = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Padding = new Padding(12, 4, 12, 10),
        };
        Controls.Add(_legend);

        _chart = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BackColor,
        };
        // Panel は既定でダブルバッファではないため、ちらつき防止に有効化する
        typeof(Panel).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(_chart, true);
        _chart.Paint += (_, e) => DrawChart(e.Graphics);
        _chart.MouseMove += OnChartMouseMove;
        _chart.MouseLeave += (_, _) =>
        {
            _hoverSample = null;
            _toolTip.Hide(_chart);
            _chart.Invalidate();
        };
        Controls.Add(_chart);
        _chart.BringToFront();

        // 開いている間も新しい記録を反映する
        _reloadTimer.Interval = 30_000;
        _reloadTimer.Tick += (_, _) => Reload();
        _reloadTimer.Start();

        Reload();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _reloadTimer.Dispose();
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    private RadioButton MakePeriodButton(string text, TimeSpan period, bool isChecked)
    {
        var button = new RadioButton
        {
            Text = text,
            Checked = isChecked,
            AutoSize = true,
            Appearance = Appearance.Button,
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White,
            Margin = new Padding(0, 0, 6, 0),
            Padding = new Padding(8, 2, 8, 2),
        };
        button.CheckedChanged += (_, _) =>
        {
            if (button.Checked)
            {
                _period = period;
                _hoverSample = null;
                _chart.Invalidate();
            }
        };
        return button;
    }

    /// <summary>履歴ファイルを読み直し、凡例とグラフを更新する。</summary>
    private void Reload()
    {
        _samples = _store.LoadAll();

        // 機器ごとに色を割り当てる（出現順。既に割り当て済みは維持）
        foreach (var sample in _samples)
        {
            if (!_colors.ContainsKey(sample.Series))
            {
                _colors[sample.Series] = Palette[_colors.Count % Palette.Length];
            }
        }

        RebuildLegend();
        _chart.Invalidate();
    }

    private void RebuildLegend()
    {
        _legend.SuspendLayout();
        _legend.Controls.Clear();

        // 機器ごとの最新値（凡例に表示する）
        var latest = new Dictionary<string, HistorySample>();
        foreach (var sample in _samples)
        {
            if (!latest.TryGetValue(sample.Series, out var current)
                || sample.Time > current.Time)
            {
                latest[sample.Series] = sample;
            }
        }

        foreach (var (series, sample) in latest.OrderBy(kv => kv.Key))
        {
            var color = _colors[series];
            var box = new CheckBox
            {
                Text = $"■ {series} {sample.Percent}%"
                       + (sample.Charging ? " ⚡" : ""),
                Checked = !_hiddenSeries.Contains(series),
                AutoSize = true,
                ForeColor = color,
                Margin = new Padding(0, 2, 14, 2),
            };
            box.CheckedChanged += (_, _) =>
            {
                if (box.Checked)
                {
                    _hiddenSeries.Remove(series);
                }
                else
                {
                    _hiddenSeries.Add(series);
                }

                _hoverSample = null;
                _chart.Invalidate();
            };
            _legend.Controls.Add(box);
        }

        if (latest.Count == 0)
        {
            _legend.Controls.Add(new Label
            {
                Text = "まだ記録がありません。",
                AutoSize = true,
                ForeColor = Color.Gray,
            });
        }

        _legend.ResumeLayout();
    }

    // ---------- グラフ描画 ----------

    private Rectangle PlotArea => new(
        52, 14,
        Math.Max(50, _chart.ClientSize.Width - 52 - 18),
        Math.Max(50, _chart.ClientSize.Height - 14 - 38));

    private void DrawChart(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var plot = PlotArea;
        var now = DateTimeOffset.Now;
        var start = now - _period;

        using var gridPen = new Pen(Color.FromArgb(55, 55, 65));
        using var axisPen = new Pen(Color.FromArgb(110, 110, 125));
        using var labelBrush = new SolidBrush(Color.FromArgb(170, 170, 185));
        using var labelFont = new Font("Yu Gothic UI", 9f);

        // 横グリッド（0〜100% を20%刻み）
        for (var percent = 0; percent <= 100; percent += 20)
        {
            var y = YForPercent(plot, percent);
            g.DrawLine(percent == 0 ? axisPen : gridPen, plot.Left, y, plot.Right, y);
            var text = percent + "%";
            var size = g.MeasureString(text, labelFont);
            g.DrawString(text, labelFont, labelBrush,
                plot.Left - size.Width - 6, y - size.Height / 2);
        }

        // 縦グリッドと時刻ラベル
        var (tickStep, tickFormat) = _period.TotalHours <= 24
            ? (TimeSpan.FromHours(4), "HH:mm")
            : _period.TotalDays <= 7
                ? (TimeSpan.FromDays(1), "M/d")
                : (TimeSpan.FromDays(5), "M/d");
        // 区切りの良い時刻から始める（24時間表示は4時間刻みの時刻に合わせる）
        var tick = AlignTick(start, tickStep);
        for (; tick <= now; tick += tickStep)
        {
            var x = XForTime(plot, start, now, tick);
            if (x < plot.Left || x > plot.Right)
            {
                continue;
            }

            g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
            var text = tick.ToString(tickFormat);
            var size = g.MeasureString(text, labelFont);
            g.DrawString(text, labelFont, labelBrush,
                Math.Clamp(x - size.Width / 2, plot.Left, plot.Right - size.Width),
                plot.Bottom + 6);
        }

        // 表示対象の系列
        var visible = _samples
            .Where(s => !_hiddenSeries.Contains(s.Series))
            .GroupBy(s => s.Series)
            .Select(group => (Series: group.Key,
                Points: group.OrderBy(s => s.Time).ToList()))
            .Where(s => s.Points.Any(p => p.Time >= start))
            .ToList();

        if (_samples.Count == 0)
        {
            DrawCenterMessage(g, plot,
                "まだ記録がありません。\nしばらく使うと、ここに残量の推移が表示されます。");
            return;
        }

        if (visible.Count == 0)
        {
            DrawCenterMessage(g, plot,
                "この期間の記録がありません。\n期間を長くするか、凡例のチェックを確認してください。");
            return;
        }

        // 線はプロット範囲で切り取る（期間開始前の点からの線も含めるため）
        var graphicsState = g.Save();
        g.SetClip(plot);
        // 記録が途切れた区間（切断中など）は線をつながない
        var maxGap = TimeSpan.FromTicks(_period.Ticks / 10);

        foreach (var (series, points) in visible)
        {
            var color = _colors[series];
            using var pen = new Pen(color, 2f);
            using var brush = new SolidBrush(color);

            // 期間開始直前の1点も含めて、開始時点の線を引く
            var window = points.Where(p => p.Time <= now).ToList();
            var firstInWindow = window.FindIndex(p => p.Time >= start);
            var from = firstInWindow > 0 ? firstInWindow - 1 : 0;

            PointF? previous = null;
            DateTimeOffset? previousTime = null;
            for (var i = from; i < window.Count; i++)
            {
                var sample = window[i];
                var point = new PointF(
                    XForTime(plot, start, now, sample.Time),
                    YForPercent(plot, sample.Percent));

                if (previous is { } prev && previousTime is { } prevTime
                    && sample.Time - prevTime <= maxGap)
                {
                    g.DrawLine(pen, prev, point);
                }

                // 充電中のサンプルには点マーカーを付ける
                if (sample.Charging && sample.Time >= start)
                {
                    g.FillEllipse(brush, point.X - 3, point.Y - 3, 6, 6);
                }
                // 点が少ない期間（記録開始直後など）は通常の点も見せる
                else if (window.Count - from <= 60 && sample.Time >= start)
                {
                    g.FillEllipse(brush, point.X - 2, point.Y - 2, 4, 4);
                }

                previous = point;
                previousTime = sample.Time;
            }
        }

        g.Restore(graphicsState);

        // ホバー中の点のマーカー
        if (_hoverSample is { } hover && _colors.TryGetValue(hover.Series, out var hc))
        {
            using var pen = new Pen(hc, 2f);
            using var brush = new SolidBrush(Color.White);
            g.FillEllipse(brush, _hoverPoint.X - 4, _hoverPoint.Y - 4, 8, 8);
            g.DrawEllipse(pen, _hoverPoint.X - 4, _hoverPoint.Y - 4, 8, 8);
        }
    }

    private void DrawCenterMessage(Graphics g, Rectangle plot, string text)
    {
        using var font = new Font("Yu Gothic UI", 11f);
        using var brush = new SolidBrush(Color.FromArgb(170, 170, 185));
        var size = g.MeasureString(text, font);
        g.DrawString(text, font, brush,
            plot.Left + (plot.Width - size.Width) / 2,
            plot.Top + (plot.Height - size.Height) / 2);
    }

    private static float XForTime(
        Rectangle plot, DateTimeOffset start, DateTimeOffset end, DateTimeOffset time)
    {
        var ratio = (time - start).TotalSeconds / (end - start).TotalSeconds;
        return plot.Left + (float)(plot.Width * ratio);
    }

    private static float YForPercent(Rectangle plot, int percent)
        => plot.Bottom - plot.Height * percent / 100f;

    private static DateTimeOffset AlignTick(DateTimeOffset start, TimeSpan step)
    {
        // ローカル時刻の 0時を基準に step 刻みへそろえる
        var local = start.ToLocalTime();
        var dayStart = new DateTimeOffset(local.Date, local.Offset);
        var elapsed = local - dayStart;
        var aligned = dayStart
            + TimeSpan.FromTicks((elapsed.Ticks / step.Ticks + 1) * step.Ticks);
        return aligned;
    }

    // ---------- ホバー ----------

    private void OnChartMouseMove(object? sender, MouseEventArgs e)
    {
        var plot = PlotArea;
        var now = DateTimeOffset.Now;
        var start = now - _period;

        HistorySample? nearest = null;
        var nearestPoint = Point.Empty;
        var nearestDistance = double.MaxValue;

        foreach (var sample in _samples)
        {
            if (sample.Time < start || sample.Time > now
                || _hiddenSeries.Contains(sample.Series))
            {
                continue;
            }

            var x = XForTime(plot, start, now, sample.Time);
            var y = YForPercent(plot, sample.Percent);
            var dx = x - e.X;
            var dy = y - e.Y;
            var distance = dx * dx + dy * dy;
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = sample;
                nearestPoint = new Point((int)Math.Round(x), (int)Math.Round(y));
            }
        }

        // 近く（約28px以内）に点があるときだけ表示する
        if (nearest is null || nearestDistance > 28 * 28)
        {
            if (_hoverSample is not null)
            {
                _hoverSample = null;
                _toolTip.Hide(_chart);
                _chart.Invalidate();
            }

            return;
        }

        if (!Equals(_hoverSample, nearest))
        {
            _hoverSample = nearest;
            _hoverPoint = nearestPoint;
            _toolTip.Show(
                $"{nearest.Series} {nearest.Percent}%"
                + (nearest.Charging ? " ⚡充電中" : "")
                + $"\n{nearest.Time:yyyy/MM/dd HH:mm}",
                _chart, nearestPoint.X + 14, nearestPoint.Y - 10, 3000);
            _chart.Invalidate();
        }
    }
}
