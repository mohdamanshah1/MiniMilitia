using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MiniMilitiaController;

internal sealed class MainForm : Form
{
    private static readonly Color Background = Color.FromArgb(18, 22, 29);
    private static readonly Color Surface = Color.FromArgb(27, 34, 43);
    private static readonly Color Raised = Color.FromArgb(39, 48, 59);
    private static readonly Color TextColor = Color.FromArgb(240, 243, 248);
    private static readonly Color Muted = Color.FromArgb(165, 178, 195);
    private static readonly Color Accent = Color.FromArgb(250, 175, 90);
    private readonly BotRuntime runtime;
    private readonly VideoPanel video = new();
    private readonly Button start;
    private readonly Button connect;
    private readonly ComboBox team;
    private readonly Button move;
    private readonly Button fire;
    private readonly Button origin;
    private readonly Label status;
    private readonly Label connection;
    private readonly Label metrics;
    private readonly Label instruction;
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 75 };
    private string? directory;
    private CancellationTokenSource? cancellation;
    private Task? connectionTask;
    private int calibration;
    private bool originSaveFailed, startAfterMark;
    private bool closing;

    public MainForm(string? directory, string? monitorFile = null)
    {
        this.directory = directory;
        runtime = new BotRuntime(AimOriginSettings.Load(), monitorFile);
        Text = "Mini Militia Controller 2.0";
        BackColor = Background;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(1100, 705);
        MinimumSize = new Size(900, 682);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(26, 18, 26, 16),
            ColumnCount = 2,
            RowCount = 3
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 275));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        Controls.Add(layout);

        var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var title = Label("Mini Militia Controller", 25, TextColor, true);
        title.Dock = DockStyle.None;
        title.Location = new Point(-4, 0);
        title.AutoSize = true;
        var subtitle = Label("Live phone preview and automated match controls", 10, Muted);
        subtitle.Dock = DockStyle.None;
        subtitle.Location = new Point(0, 46);
        subtitle.AutoSize = true;
        header.Controls.Add(title);
        header.Controls.Add(subtitle);
        layout.Controls.Add(header, 0, 0);
        layout.SetColumnSpan(header, 2);

        video.Dock = DockStyle.Fill;
        video.Margin = new Padding(0, 0, 16, 0);
        video.MouseClick += SelectControlPoint;
        layout.Controls.Add(video, 0, 1);

        var sidebar = new TableLayoutPanel
        {
            BackColor = Surface,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(15),
            ColumnCount = 1,
            RowCount = 12
        };
        sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 31, 48, 46, 44, 24, 34, 14, 34, 36, 36, 36 })
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(sidebar, 1, 1);

        sidebar.Controls.Add(Label("Match control", 15, TextColor, true), 0, 0);
        status = Label("Phone disconnected", 10, Muted);
        sidebar.Controls.Add(status, 0, 1);
        start = CreateButton("Start bot", true);
        start.Enabled = false;
        start.Click += (_, _) =>
        {
            var state = runtime.State;
            if (state.Armed)
                runtime.StopBot();
            else if (state.Controls.AimOrigin is null)
            {
                calibration = 3;
                startAfterMark = true;
            }
            else
                runtime.StartBot();
            RefreshUI();
        };
        sidebar.Controls.Add(start, 0, 2);
        connect = CreateButton("Connect phone");
        connect.Click += (_, _) => StartConnection();
        sidebar.Controls.Add(connect, 0, 3);

        sidebar.Controls.Add(Label("My team", 10, Muted, true), 0, 4);
        team = CreateTeamSelector();
        team.SelectedIndexChanged += (_, _) =>
        {
            runtime.UpdateTeam(team.SelectedItem is TeamColor color ? color : null);
        };
        sidebar.Controls.Add(team, 0, 5);
        sidebar.Controls.Add(Label("Control alignment", 12, TextColor, true), 0, 7);
        move = CalibrationButton("Movement stick", 1);
        fire = CalibrationButton("Aim / fire stick", 2);
        origin = CalibrationButton("Mark your player", 3);
        sidebar.Controls.Add(move, 0, 8);
        sidebar.Controls.Add(fire, 0, 9);
        sidebar.Controls.Add(origin, 0, 10);
        instruction = Label("Mark your player in the preview.", 9, Muted);
        instruction.Padding = new Padding(0, 6, 0, 0);
        sidebar.Controls.Add(instruction, 0, 11);

        connection = Label("Phone disconnected", 10, Muted);
        connection.TextAlign = ContentAlignment.MiddleLeft;
        metrics = Label("— FPS  ·  Boost —", 10, Muted);
        metrics.TextAlign = ContentAlignment.MiddleRight;
        layout.Controls.Add(connection, 0, 2);
        layout.Controls.Add(metrics, 1, 2);

        refresh.Tick += (_, _) => RefreshUI();
        Shown += (_, _) =>
        {
            refresh.Start();
            if (this.directory is not null)
                StartConnection();
            else
                RefreshUI();
        };
        FormClosing += StopOnClose;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            calibration = 0;
            startAfterMark = false;
            runtime.StopBot();
            RefreshUI();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void StartConnection()
    {
        if (connectionTask is { IsCompleted: false })
            return;
        if (!Program.IsScrcpyDirectory(directory))
        {
            using FolderBrowserDialog select = new()
            {
                Description = "Select the extracted Windows folder for scrcpy 4.1.",
                UseDescriptionForTitle = true
            };
            if (select.ShowDialog(this) != DialogResult.OK)
                return;
            if (!Program.IsScrcpyDirectory(select.SelectedPath))
            {
                MessageBox.Show(this, "Choose the extracted 64-bit scrcpy 4.1 folder.", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            directory = select.SelectedPath;
        }

        cancellation?.Dispose();
        var lifetime = new CancellationTokenSource();
        cancellation = lifetime;
        string selectedDirectory = directory!;
        status.Text = "Connecting to the phone…";
        connectionTask = Task.Run(() => runtime.RunAsync(selectedDirectory, lifetime.Token));
        RefreshUI();
    }

    private async void StopOnClose(object? sender, FormClosingEventArgs args)
    {
        if (connectionTask is not { IsCompleted: false })
        {
            refresh.Dispose();
            cancellation?.Dispose();
            return;
        }

        args.Cancel = true;
        if (closing)
            return;
        closing = true;
        runtime.StopBot();
        cancellation?.Cancel();
        await connectionTask;
        Close();
    }

    private Button CalibrationButton(string title, int point)
    {
        Button button = CreateButton(title);
        button.Click += (_, _) =>
        {
            runtime.StopBot();
            calibration = point;
            startAfterMark = false;
            RefreshUI();
        };
        return button;
    }

    private void SelectControlPoint(object? sender, MouseEventArgs args)
    {
        if (calibration == 0 || video.Normalize(args.Location) is not { } local)
            return;
        Controls current = runtime.State.Controls;
        current = calibration switch
        {
            1 => current with { Move = local },
            2 => current with { Fire = local },
            _ => current with { AimOrigin = local }
        };
        runtime.UpdateControls(current, calibration == 3 ? video.ActiveMatchFrame : null);
        if (calibration == 3)
        {
            originSaveFailed = !AimOriginSettings.Save(local);
            if (startAfterMark)
                runtime.StartBot();
        }
        calibration = 0;
        startAfterMark = false;
        RefreshUI();
    }

    private void RefreshUI()
    {
        var state = runtime.State;
        BotPreview? preview = runtime.Preview;
        bool pending = connectionTask is { IsCompleted: false };
        bool ready = state.Connected && preview is not null;
        status.Text = !pending && !state.Connected && directory is null
            ? "Open scrcpy, then connect your phone." : state.Status;

        start.Enabled = ready && !closing && (state.Armed || calibration == 0);
        start.Text = state.Armed ? "Stop bot  (Esc)" :
            state.Controls.AimOrigin.HasValue ? "Start bot" :
            startAfterMark ? "Click your player in the preview" : "Mark player & start";
        start.BackColor = state.Armed ? Color.FromArgb(245, 112, 105) : Accent;
        connect.Enabled = !pending && !closing;
        connect.Text = state.Connected ? "Phone connected" : pending ? "Connecting…" : "Connect phone";
        move.Enabled = fire.Enabled = ready && !state.Armed;
        origin.Enabled = ready && !closing;
        connection.Text = state.Armed ? "●  Bot has control" :
            state.Connected ? "●  Phone connected" : pending ? "●  Connecting" : "●  Phone disconnected";
        connection.ForeColor = state.Armed ? Accent : state.Connected ? Color.FromArgb(122, 227, 181) : Muted;
        metrics.Text = preview is null ? "— FPS  ·  Boost —" : preview.View.InMatch || preview.View.Respawning
            ? $"{preview.Fps:0} FPS  ·  Boost {preview.View.Fuel:P0}  ·  {preview.Touches} touches"
            : $"{preview.Fps:0} FPS  ·  Boost —";
        instruction.Text = calibration switch
        {
            1 => "Click the center of the movement stick in the preview.",
            2 => "Click the center of the aim / fire stick in the preview.",
            3 when startAfterMark => "Click your position in the preview to start the bot.",
            3 => "Click the center of your player in the phone preview.",
            _ when !state.Controls.AimOrigin.HasValue => "Mark your player to initialize tracking.",
            _ when originSaveFailed => "Aim origin set for this session.",
            _ when preview?.View.PlayerTracked == true => "The crosshair follows your tracked player.",
            _ => "The crosshair uses your mark while your player is obscured."
        };
        video.SetPreview(preview, state.Controls, calibration != 0 || state.Armed, calibration != 0);
    }

    private static Label Label(string value, float size, Color color, bool bold = false) => new()
    {
        Text = value,
        ForeColor = color,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
        Dock = DockStyle.Fill,
        Margin = Padding.Empty
    };

    private static ComboBox CreateTeamSelector()
    {
        var selector = new ComboBox
        {
            Dock = DockStyle.Top,
            BackColor = Raised,
            ForeColor = TextColor,
            Margin = Padding.Empty,
            DropDownStyle = ComboBoxStyle.DropDownList,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 24,
            AccessibleName = "My team"
        };
        selector.Items.Add("Free-for-all");
        foreach (TeamColor color in Enum.GetValues<TeamColor>())
            selector.Items.Add(color);
        selector.SelectedIndex = 0;
        selector.DrawItem += (_, args) =>
        {
            args.DrawBackground();
            if (args.Index < 0)
                return;
            object? item = selector.Items[args.Index];
            Rectangle text = args.Bounds;
            text.X += 7;
            if (item is TeamColor color)
            {
                using var swatch = new SolidBrush(TeamPalette.Swatch(color));
                args.Graphics.FillEllipse(swatch, text.X, text.Y + (text.Height - 11) / 2, 11, 11);
                text.X += 19;
            }
            text.Width = Math.Max(1, args.Bounds.Right - text.X);
            TextRenderer.DrawText(args.Graphics, item?.ToString() ?? "", selector.Font, text, TextColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            args.DrawFocusRectangle();
        };
        return selector;
    }

    private static Button CreateButton(string value, bool primary = false)
    {
        var button = new Button
        {
            Text = value,
            BackColor = primary ? Accent : Raised,
            ForeColor = primary ? Background : TextColor,
            UseVisualStyleBackColor = false,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            Cursor = Cursors.Hand,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 6)
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    private sealed class VideoPanel : Panel
    {
        private BotPreview? preview;
        private Bitmap? bitmap;
        private Controls alignment;
        private bool overlays;
        private bool selecting;

        public VideoPanel()
        {
            BackColor = Color.FromArgb(11, 14, 20);
            DoubleBuffered = true;
        }

        public void SetPreview(BotPreview? next, Controls controls, bool showOverlays, bool calibrating)
        {
            bool pictureChanged = !ReferenceEquals(preview, next);
            if (pictureChanged)
            {
                bitmap?.Dispose();
                bitmap = next is null ? null : MakeBitmap(next.Frame);
                preview = next;
            }
            if (selecting != calibrating)
                Cursor = calibrating ? Cursors.Cross : Cursors.Default;

            if (pictureChanged || alignment != controls || overlays != showOverlays || selecting != calibrating)
            {
                alignment = controls;
                overlays = showOverlays;
                selecting = calibrating;
                Invalidate();
            }
        }

        public VideoFrame? ActiveMatchFrame => preview is { View.InMatch: true } current ? current.Frame : null;

        public Vector2? Normalize(Point position)
        {
            Rectangle area = ImageBounds();
            if (preview is null || !area.Contains(position))
                return null;
            var point = new Vector2((float)(position.X - area.X) / area.Width,
                (float)(position.Y - area.Y) / area.Height);
            Vector2 local = preview.View.Viewport.ToViewport(point);
            return local.X is >= 0 and < 1 && local.Y is >= 0 and < 1 ? local : null;
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            Graphics canvas = args.Graphics;
            Rectangle area = ImageBounds();
            if (bitmap is null)
            {
                TextRenderer.DrawText(canvas, "Phone preview", Font, ClientRectangle, Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            canvas.InterpolationMode = InterpolationMode.Bilinear;
            canvas.DrawImage(bitmap, area);
            if (overlays && preview is not null)
            {
                canvas.SmoothingMode = SmoothingMode.AntiAlias;
                using Pen controls = new(Color.FromArgb(210, 144, 217, 249), 2);
                DrawRing(canvas, controls, DisplayPoint(preview.View.Viewport.ToScreen(alignment.Move), area), 8);
                DrawRing(canvas, controls, DisplayPoint(preview.View.Viewport.ToScreen(alignment.Fire), area), 8);
                if (preview.View.AimOrigin is { } marked && preview.View.Opponent is { } opponent)
                {
                    using Pen aim = new(opponent.Team is { } team ? TeamPalette.Swatch(team) :
                        opponent.Visible ? Accent : Color.FromArgb(230, 239, 107, 108), 2)
                    {
                        DashStyle = opponent.Visible ? DashStyle.Solid : DashStyle.Dash
                    };
                    PointF target = DisplayPoint(opponent.Position, area);
                    DrawRing(canvas, aim, target, 10);
                    canvas.DrawLine(aim, DisplayPoint(marked, area), target);
                }
            }
            if (preview is not null && alignment.AimOrigin is { } aimOrigin)
            {
                PointF cross = DisplayPoint(preview.View.AimOrigin ?? preview.View.Viewport.ToScreen(aimOrigin), area);
                using Pen marker = new(preview.View.PlayerTracked ? Color.FromArgb(111, 218, 248) : Accent, 2);
                DrawRing(canvas, marker, cross, 7);
                canvas.DrawLine(marker, cross.X - 12, cross.Y, cross.X - 4, cross.Y);
                canvas.DrawLine(marker, cross.X + 4, cross.Y, cross.X + 12, cross.Y);
                canvas.DrawLine(marker, cross.X, cross.Y - 12, cross.X, cross.Y - 4);
                canvas.DrawLine(marker, cross.X, cross.Y + 4, cross.X, cross.Y + 12);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                bitmap?.Dispose();
            base.Dispose(disposing);
        }

        private Rectangle ImageBounds()
        {
            if (bitmap is null || ClientSize.Width == 0 || ClientSize.Height == 0)
                return Rectangle.Empty;
            float scale = Math.Min((float)ClientSize.Width / bitmap.Width, (float)ClientSize.Height / bitmap.Height);
            int width = (int)(bitmap.Width * scale), height = (int)(bitmap.Height * scale);
            return new Rectangle((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
        }

        private static PointF DisplayPoint(Vector2 point, Rectangle area) =>
            new(area.X + point.X * area.Width, area.Y + point.Y * area.Height);

        private static void DrawRing(Graphics graphics, Pen pen, PointF point, float radius) =>
            graphics.DrawEllipse(pen, point.X - radius, point.Y - radius, radius * 2, radius * 2);

        private static Bitmap MakeBitmap(VideoFrame frame)
        {
            Bitmap picture = new(frame.Width, frame.Height, PixelFormat.Format24bppRgb);
            BitmapData data = picture.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
                ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int row = frame.Width * 3;
                for (int y = 0; y < frame.Height; y++)
                    Marshal.Copy(frame.Bgr, y * row, data.Scan0 + y * data.Stride, row);
            }
            finally { picture.UnlockBits(data); }
            return picture;
        }
    }
}
