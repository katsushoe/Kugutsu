using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Kugutsu.App;

/// <summary>MCPサーバの操作受付状態。トレイアイコンのランプとメニューのランプに使う。</summary>
internal enum McpServerLampState
{
    Accepting,
    Transitioning,
    Stopped
}

/// <summary>Kugutsuアイコンへ状態ランプを重ねたトレイアイコンと、メニュー用ランプ画像を保持する。</summary>
internal sealed class TrayStatusIcons : IDisposable
{
    private static readonly Color AcceptingColor = Color.FromArgb(46, 204, 64);
    private static readonly Color TransitioningColor = Color.FromArgb(240, 173, 40);
    private static readonly Color StoppedColor = Color.FromArgb(150, 150, 150);

    private readonly Icon _accepting;
    private readonly Icon _transitioning;
    private readonly Icon _stopped;
    private readonly Image _acceptingLed;
    private readonly Image _transitioningLed;
    private readonly Image _stoppedLed;

    internal TrayStatusIcons()
    {
        using var baseIcon = KugutsuIcon.Load(SystemInformation.SmallIconSize);
        _accepting = WithBadge(baseIcon, AcceptingColor);
        _transitioning = WithBadge(baseIcon, TransitioningColor);
        _stopped = WithBadge(baseIcon, StoppedColor);
        _acceptingLed = CreateLed(AcceptingColor);
        _transitioningLed = CreateLed(TransitioningColor);
        _stoppedLed = CreateLed(StoppedColor);
    }

    internal static McpServerLampState StateOf(EmergencyStopStatus status) =>
        status.ShuttingDown || status.ForceUnlockPending || status.StopConfirmationPending
            ? McpServerLampState.Transitioning
            : status.Active ? McpServerLampState.Stopped : McpServerLampState.Accepting;

    internal Icon For(McpServerLampState state) => state switch
    {
        McpServerLampState.Accepting => _accepting,
        McpServerLampState.Transitioning => _transitioning,
        _ => _stopped
    };

    internal Image Led(McpServerLampState state) => state switch
    {
        McpServerLampState.Accepting => _acceptingLed,
        McpServerLampState.Transitioning => _transitioningLed,
        _ => _stoppedLed
    };

    public void Dispose()
    {
        _accepting.Dispose();
        _transitioning.Dispose();
        _stopped.Dispose();
        _acceptingLed.Dispose();
        _transitioningLed.Dispose();
        _stoppedLed.Dispose();
    }

    private static Image CreateLed(Color color)
    {
        // Itoguruma・Moyai・KelpieSSHのトレイと同じ横長のランプ。
        var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = new GraphicsPath();
        var bounds = new RectangleF(0.5f, 4.5f, 15f, 7f);
        path.AddArc(bounds.X, bounds.Y, bounds.Height, bounds.Height, 90, 180);
        path.AddArc(bounds.Right - bounds.Height, bounds.Y, bounds.Height, bounds.Height, 270, 180);
        path.CloseFigure();
        using var fill = new SolidBrush(color);
        using var outline = new Pen(ControlPaint.Dark(color), 1f);
        using var shine = new SolidBrush(Color.FromArgb(120, Color.White));
        graphics.FillPath(fill, path);
        graphics.FillEllipse(shine, 4f, 5.5f, 8f, 2.5f);
        graphics.DrawPath(outline, path);
        return bitmap;
    }

    private static Icon WithBadge(Icon baseIcon, Color color)
    {
        // アイコン右下に円形ランプを重ねる。白い人形に白縁が溶け込まないよう、
        // 外側から黒縁・白縁・状態色の三層にする（Kugutsuアイコンの黒い輪郭に合わせる）。
        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.DrawIcon(baseIcon, new Rectangle(Point.Empty, size));
            var diameter = Math.Max(9f, MathF.Round(size.Width * 0.6f));
            var rim = Math.Max(1f, MathF.Round(size.Width / 16f));
            var lamp = new RectangleF(size.Width - diameter, size.Height - diameter, diameter, diameter);
            using (var edge = new SolidBrush(Color.FromArgb(16, 16, 16))) graphics.FillEllipse(edge, lamp);
            lamp.Inflate(-rim, -rim);
            using (var ring = new SolidBrush(Color.White)) graphics.FillEllipse(ring, lamp);
            lamp.Inflate(-rim, -rim);
            using (var fill = new SolidBrush(color)) graphics.FillEllipse(fill, lamp);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
