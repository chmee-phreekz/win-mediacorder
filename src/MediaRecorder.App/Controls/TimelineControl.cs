using System;
using System.Collections.Generic;
using System.Linq;
using MediaRecorder.Core.Editing;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace MediaRecorder.App.Controls;

public sealed class AssetDroppedEventArgs(Guid assetId, int track, TimeSpan time) : EventArgs
{
    public Guid AssetId { get; } = assetId;
    public int Track { get; } = track;
    public TimeSpan Time { get; } = time;
}

public sealed class EffectDroppedEventArgs(Guid clipId, EffectTool tool, bool atHead) : EventArgs
{
    public Guid ClipId { get; } = clipId;
    public EffectTool Tool { get; } = tool;
    /// <summary>In der vorderen Clip-Hälfte abgelegt.</summary>
    public bool AtHead { get; } = atHead;
}

/// <summary>
/// Timeline mit drei Spuren (V2 oben, V1 darunter, A1 = reine Audiospur unten) mit Zeitlineal, Abspielkopf, In/Out-Bereich,
/// Verschieben (auch zwischen V1 und V2; Audio bleibt auf A1), Kanten-Trimmen, Einrasten, Zoom (Strg+Mausrad), Drag &amp; Drop aus dem Medienpool
/// und Marker-Fähnchen im Lineal (anklicken = auswählen und hinspringen, Rechtsklick = Farbe/Löschen).
/// Reines Code-Control: zeichnet bei jeder Modelländerung neu; der Abspielkopf wird separat und billig aktualisiert.
/// </summary>
public sealed class TimelineControl : UserControl
{
    /// <summary>Format der Drag-&amp;-Drop-Nutzlast aus dem Medienpool: "asset:{guid}".</summary>
    public const string DragPrefix = "asset:";
    /// <summary>Effekt-Symbole: Text "effect:{EffectTool}", zusätzlich als Eigenschaft (in DragOver synchron lesbar).</summary>
    public const string EffectDragPrefix = "effect:";
    public const string EffectDragProperty = "MediaRecorder.EffectTool";

    private const double RulerHeight = 30;
    private const double TrackHeight = 78;
    private const double WaveHeight = 30;
    private const double TrackGap = 6;
    private const double EdgeGrab = 7;
    private const double SnapPixels = 8;
    private const double MinPps = 2, MaxPps = 800;
    private const double FlagWidth = 11, FlagHeight = 9, FlagGrab = 3;

    /// <summary>Fähnchenfarben, Index = <see cref="TimelineMarker.ColorIndex"/>.</summary>
    public static readonly (string Name, Color Color)[] MarkerColors =
    [
        ("Gelb", Color.FromArgb(255, 250, 204, 21)),
        ("Orange", Color.FromArgb(255, 249, 115, 22)),
        ("Rot", Color.FromArgb(255, 239, 68, 68)),
        ("Pink", Color.FromArgb(255, 236, 72, 153)),
        ("Cyan", Color.FromArgb(255, 34, 211, 238)),
        ("Grün", Color.FromArgb(255, 74, 222, 128)),
    ];
    private static readonly TimeSpan TailPadding = TimeSpan.FromSeconds(30);

    private readonly ScrollViewer _scroll;
    private readonly Canvas _canvas;
    private readonly Rectangle _playheadLine;
    private readonly Polygon _playheadHandle;
    private readonly Dictionary<Guid, Border> _clipVisuals = new();
    private readonly Rectangle _dropHint;

    private Timeline? _timeline;
    private double _pps = 60;
    private TimeSpan _playhead;
    private Guid? _selected;
    private TimeSpan? _in, _out;
    private MarkerList? _markers;
    private Guid? _selectedMarker;

    private enum DragMode { None, Scrub, Move, TrimLeft, TrimRight }
    private DragMode _mode;
    private TimelineClip? _dragClip;
    private TimeSpan _grabOffset;
    private TimeSpan _dragStart;
    private int _dragTrack;
    private TimeSpan _dragEdge;

    public TimelineControl()
    {
        _canvas = new Canvas
        {
            Background = new SolidColorBrush(Colors.Transparent), // nötig für Treffertests auf leeren Flächen
            AllowDrop = true,
            Height = RulerHeight + Timeline.TrackCount * TrackHeight + (Timeline.TrackCount - 1) * TrackGap + 8,
        };
        _scroll = new ScrollViewer
        {
            Content = _canvas,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            ZoomMode = ZoomMode.Disabled,
        };

        _playheadLine = new Rectangle { Width = 2, Fill = Brush("PlayheadColor", Color.FromArgb(255, 255, 77, 79)), IsHitTestVisible = false };
        _playheadHandle = new Polygon
        {
            Points = { new Point(-6, 0), new Point(6, 0), new Point(6, 8), new Point(0, 14), new Point(-6, 8) },
            Fill = _playheadLine.Fill,
            IsHitTestVisible = false,
        };

        _dropHint = new Rectangle
        {
            Fill = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            Stroke = new SolidColorBrush(Colors.White),
            StrokeThickness = 2,
            RadiusX = 4,
            RadiusY = 4,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        var headers = new StackPanel { Width = 96, Spacing = TrackGap, Padding = new Thickness(0, RulerHeight, 0, 0) };
        headers.Children.Add(TrackHeader("V2", "Overlay", "TrackV2Color"));
        headers.Children.Add(TrackHeader("V1", "Hauptspur", "TrackV1Color"));
        headers.Children.Add(TrackHeader("A1", "Audio", "TrackA1Color"));

        var root = new Grid { ColumnSpacing = 4 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_scroll, 1);
        root.Children.Add(headers);
        root.Children.Add(_scroll);
        Content = root;

        _canvas.PointerPressed += OnPointerPressed;
        _canvas.PointerMoved += OnPointerMoved;
        _canvas.PointerReleased += OnPointerReleased;
        _canvas.PointerCaptureLost += (_, _) => CancelDrag();
        _canvas.DragOver += OnDragOver;
        _canvas.DragLeave += (_, _) => HideDropHint();
        _canvas.Drop += OnDrop;
        _scroll.PointerWheelChanged += OnWheel;
        _scroll.SizeChanged += (_, _) => Rebuild();
    }

    // ---------- öffentliche API ----------

    public event EventHandler<TimeSpan>? PlayheadScrubbed;
    public event EventHandler<Guid?>? SelectionChanged;
    public event EventHandler<AssetDroppedEventArgs>? AssetDropped;
    /// <summary>Ein Effekt-Symbol wurde auf einen Clip gezogen.</summary>
    public event EventHandler<EffectDroppedEventArgs>? EffectDropped;
    /// <summary>Liefert das Kontextmenü (Rechtsklick) für einen Clip, z. B. Effekte bearbeiten/entfernen.</summary>
    public Func<TimelineClip, MenuFlyout?>? ClipMenuProvider { get; set; }
    /// <summary>Ein Marker-Fähnchen wurde angeklickt (null = Auswahl aufgehoben).</summary>
    public event EventHandler<Guid?>? MarkerClicked;
    /// <summary>Kontextmenü (Rechtsklick) für ein Marker-Fähnchen.</summary>
    public Func<TimelineMarker, MenuFlyout?>? MarkerMenuProvider { get; set; }
    /// <summary>Hinweis für den Nutzer, z. B. wenn eine Zielposition belegt ist.</summary>
    public event EventHandler<string>? EditRejected;

    public Timeline? Timeline
    {
        get => _timeline;
        set
        {
            if (_timeline is not null) _timeline.Changed -= OnTimelineChanged;
            _timeline = value;
            if (_timeline is not null) _timeline.Changed += OnTimelineChanged;
            Rebuild();
        }
    }

    public MarkerList? Markers
    {
        get => _markers;
        set
        {
            if (_markers is not null) _markers.Changed -= OnMarkersChanged;
            _markers = value;
            if (_markers is not null) _markers.Changed += OnMarkersChanged;
            Rebuild();
        }
    }

    public Guid? SelectedMarkerId
    {
        get => _selectedMarker;
        set { if (_selectedMarker == value) return; _selectedMarker = value; Rebuild(); }
    }

    private void OnMarkersChanged(object? sender, EventArgs e) => Rebuild();

    /// <summary>Liefert die Wellenform eines Mediums (null = noch nicht berechnet oder kein Ton).</summary>
    public Func<Guid, Waveform?>? WaveformProvider { get; set; }

    /// <summary>Neu zeichnen, z. B. wenn eine Wellenform fertig berechnet wurde.</summary>
    public void Refresh() => Rebuild();

    /// <summary>Bildrate für Einrasten auf Frames (Projektbildrate).</summary>
    public double FrameRate { get; set; } = 30;

    public double PixelsPerSecond
    {
        get => _pps;
        set { _pps = Math.Clamp(value, MinPps, MaxPps); Rebuild(); }
    }

    public TimeSpan Playhead
    {
        get => _playhead;
        set { _playhead = value < TimeSpan.Zero ? TimeSpan.Zero : value; UpdatePlayhead(); }
    }

    public Guid? SelectedClipId
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Rebuild(); }
    }

    public void SetRange(TimeSpan? inPoint, TimeSpan? outPoint)
    {
        _in = inPoint;
        _out = outPoint;
        Rebuild();
    }

    /// <summary>Passt den Zoom so an, dass die ganze Timeline sichtbar ist.</summary>
    public void ZoomToFit()
    {
        var seconds = Math.Max(5, (_timeline?.Duration ?? TimeSpan.Zero).TotalSeconds * 1.05);
        var width = Math.Max(200, _scroll.ViewportWidth);
        PixelsPerSecond = width / seconds;
        _scroll.ChangeView(0, null, null, true);
    }

    /// <summary>Scrollt mit, wenn der Abspielkopf während der Wiedergabe aus dem sichtbaren Bereich läuft.</summary>
    public void EnsurePlayheadVisible()
    {
        double x = X(_playhead);
        double left = _scroll.HorizontalOffset, right = left + _scroll.ViewportWidth;
        if (x < left || x > right - 40)
            _scroll.ChangeView(Math.Max(0, x - _scroll.ViewportWidth * 0.1), null, null, true);
    }

    // ---------- Zeichnen ----------

    private void OnTimelineChanged(object? sender, EventArgs e)
    {
        if (_selected is { } id && _timeline?.Find(id) is null)
        {
            _selected = null;
            SelectionChanged?.Invoke(this, null);
        }
        Rebuild();
    }

    private void Rebuild()
    {
        _canvas.Children.Clear();
        _clipVisuals.Clear();

        var duration = (_timeline?.Duration ?? TimeSpan.Zero) + TailPadding;
        _canvas.Width = Math.Max(_scroll.ViewportWidth, X(duration));
        double height = _canvas.Height;

        // Spurhintergründe
        for (int track = Timeline.TrackCount - 1; track >= 0; track--)
        {
            var bg = new Rectangle
            {
                Width = _canvas.Width,
                Height = TrackHeight,
                Fill = ThemeBrush("ControlFillColorSecondaryBrush"),
                RadiusX = 4,
                RadiusY = 4,
            };
            Place(bg, 0, TrackY(track));
        }

        DrawRuler(_canvas.Width);
        DrawRange(height);

        if (_timeline is not null)
        {
            foreach (var clip in _timeline.AllClips)
                DrawClip(clip);
        }

        DrawMarkers(height);

        _dropHint.Visibility = Visibility.Collapsed;
        _canvas.Children.Add(_dropHint);
        _playheadLine.Height = height;
        _canvas.Children.Add(_playheadLine);
        _canvas.Children.Add(_playheadHandle);
        UpdatePlayhead();
    }

    private void DrawRuler(double width)
    {
        // Abstand der Beschriftungen so wählen, dass sie mindestens ~90 px auseinander liegen.
        double[] steps = [0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800];
        double step = steps.FirstOrDefault(s => s * _pps >= 90, 3600);
        var tickBrush = ThemeBrush("TextFillColorTertiaryBrush");

        double seconds = width / _pps;
        for (double t = 0; t <= seconds; t += step)
        {
            double x = t * _pps;
            Place(new Rectangle { Width = 1, Height = 10, Fill = tickBrush }, x, RulerHeight - 10);
            Place(new TextBlock
            {
                Text = RulerLabel(TimeSpan.FromSeconds(t), step),
                FontSize = 11,
                Foreground = tickBrush,
                IsHitTestVisible = false,
            }, x + 4, 4);

            for (int i = 1; i < 5; i++)
                Place(new Rectangle { Width = 1, Height = 4, Fill = tickBrush, Opacity = 0.6 }, x + i * step / 5 * _pps, RulerHeight - 4);
        }
    }

    private static string RulerLabel(TimeSpan t, double step) =>
        step < 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 100}"
                 : t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void DrawRange(double height)
    {
        if (_in is null && _out is null) return;
        var accent = ThemeColor("SystemAccentColor", Color.FromArgb(255, 0, 120, 215));
        var start = _in ?? TimeSpan.Zero;
        var end = _out ?? (_timeline?.Duration ?? start);
        if (end > start)
        {
            Place(new Rectangle
            {
                Width = X(end) - X(start),
                Height = height,
                Fill = new SolidColorBrush(Color.FromArgb(48, accent.R, accent.G, accent.B)),
                IsHitTestVisible = false,
            }, X(start), 0);
        }
        foreach (var marker in new[] { _in, _out })
        {
            if (marker is { } m)
                Place(new Rectangle { Width = 2, Height = height, Fill = new SolidColorBrush(accent), IsHitTestVisible = false }, X(m) - 1, 0);
        }
    }

    /// <summary>Fähnchen im Lineal, darunter eine dünne Linie in der Markerfarbe durch alle Spuren.</summary>
    private void DrawMarkers(double height)
    {
        if (_markers is null) return;
        foreach (var m in _markers.All)
        {
            var color = MarkerColors[Math.Clamp(m.ColorIndex, 0, MarkerColors.Length - 1)].Color;
            bool selected = m.Id == _selectedMarker;
            double x = X(m.Time);

            Place(new Rectangle
            {
                Width = 1,
                Height = height - RulerHeight,
                Fill = new SolidColorBrush(Color.FromArgb(selected ? (byte)200 : (byte)110, color.R, color.G, color.B)),
                IsHitTestVisible = false,
            }, x, RulerHeight);

            // Fahnenstange vom Lineal-Oberrand bis zur ersten Spur, Fahne oben rechts daran.
            Place(new Rectangle { Width = 2, Height = RulerHeight - 2, Fill = new SolidColorBrush(color), IsHitTestVisible = false }, x - 1, 2);
            var flag = new Polygon
            {
                Points = { new Point(0, 0), new Point(FlagWidth, FlagHeight / 2), new Point(0, FlagHeight) },
                Fill = new SolidColorBrush(color),
                Stroke = selected ? new SolidColorBrush(Colors.White) : null,
                StrokeThickness = selected ? 1.5 : 0,
                IsHitTestVisible = false,
            };
            Place(flag, x + 1, 2);
        }
    }

    /// <summary>
    /// Marker, dessen Fähnchen unter dem Punkt liegt. Nur die Fahne selbst zählt, damit ein Klick daneben im Lineal
    /// den Abspielkopf wie gewohnt an die Klickstelle setzt (und nicht auf den nächstgelegenen Marker springt).
    /// </summary>
    private TimelineMarker? HitMarker(Point p)
    {
        if (_markers is null || p.Y > FlagHeight + 6) return null;
        TimelineMarker? best = null;
        double bestDist = double.MaxValue;
        foreach (var m in _markers.All)
        {
            double x = X(m.Time);
            if (p.X < x - FlagGrab || p.X > x + FlagWidth + 2) continue;
            double d = Math.Abs(p.X - x);
            if (d < bestDist) { best = m; bestDist = d; }
        }
        return best;
    }

    private void DrawClip(TimelineClip clip)
    {
        var asset = _timeline!.GetAsset(clip.AssetId);
        bool selected = clip.Id == _selected;
        var baseColor = clip.Track switch
        {
            Timeline.OverlayTrack => ThemeColor("TrackV2Color", Color.FromArgb(255, 139, 92, 246)),
            Timeline.AudioTrack => ThemeColor("TrackA1Color", Color.FromArgb(255, 34, 160, 107)),
            _ => ThemeColor("TrackV1Color", Color.FromArgb(255, 47, 111, 222)),
        };

        var label = new StackPanel { Spacing = 2, IsHitTestVisible = false, Margin = new Thickness(8, 5, 8, 0) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(new FontIcon { Glyph = asset.Kind switch { MediaKind.Audio => "", MediaKind.Image => "", _ => "" }, FontSize = 12 });
        if (clip.AudioMuted)
            title.Children.Add(new FontIcon { Glyph = "", FontSize = 12 });
        title.Children.Add(new TextBlock { Text = asset.DisplayName, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        label.Children.Add(title);
        var info = Timecode.Format(clip.Duration, FrameRate);
        if (clip.Effects.Count > 0)
            info += "   " + string.Join(" ", clip.Effects.Select(e => ClipEffects.Badge(e.Kind)));
        label.Children.Add(new TextBlock { Text = info, FontSize = 11, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });

        var border = new Border
        {
            Width = Math.Max(2, X(clip.Duration)),
            Height = TrackHeight - 4,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(selected ? Lighten(baseColor, 0.25) : baseColor),
            BorderBrush = new SolidColorBrush(selected ? Colors.White : Lighten(baseColor, 0.35)),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Child = BuildClipContent(clip, asset, label, Math.Max(2, X(clip.Duration))),
            IsHitTestVisible = false, // Treffertests rechnen wir selbst (Kanten-Griffe)
        };
        var tip = $"{asset.DisplayName}\nQuelle {Timecode.Format(clip.SourceIn, FrameRate)} – {Timecode.Format(clip.SourceOut, FrameRate)}";
        if (clip.Effects.Count > 0)
            tip += "\nEffekte: " + string.Join(", ", clip.Effects.Select(e => ClipEffects.Name(e.Kind)));
        ToolTipService.SetToolTip(border, tip);
        Place(border, X(clip.Start), TrackY(clip.Track) + 2);
        _clipVisuals[clip.Id] = border;
        DrawEffectRamps(clip);
    }

    /// <summary>
    /// Blenden als Keile im Clip: Bildblenden über die ganze Höhe, Tonblenden im Wellenform-Bereich,
    /// Überblendungen als hellere „Sanduhr“ am Clipanfang.
    /// </summary>
    private void DrawEffectRamps(TimelineClip clip)
    {
        double top = TrackY(clip.Track) + 2, bottom = top + TrackHeight - 4, waveTop = bottom - WaveHeight;
        double x0 = X(clip.Start), x1 = X(clip.End);
        var shade = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
        var light = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255));

        void Wedge(double edge, double width, double y0, double y1, Brush fill)
        {
            if (width < 1) return;
            var poly = new Polygon { Fill = fill, IsHitTestVisible = false };
            poly.Points.Add(new Point(edge, y0));
            poly.Points.Add(new Point(edge, y1));
            poly.Points.Add(new Point(edge + width, y0));
            _canvas.Children.Add(poly);
        }

        double W(ClipEffectKind k) => X(ClipEffects.DurationOf(clip, k));

        Wedge(x0, W(ClipEffectKind.FadeIn), top, bottom, shade);
        Wedge(x1, -W(ClipEffectKind.FadeOut), top, bottom, shade);
        Wedge(x0, W(ClipEffectKind.AudioFadeIn), waveTop, bottom, shade);
        Wedge(x1, -W(ClipEffectKind.AudioFadeOut), waveTop, bottom, shade);

        double cw = W(ClipEffectKind.Crossfade);
        if (cw >= 1)
        {
            var hourglass = new Polygon { Fill = light, IsHitTestVisible = false };
            hourglass.Points.Add(new Point(x0, top));
            hourglass.Points.Add(new Point(x0 + cw, bottom));
            hourglass.Points.Add(new Point(x0, bottom));
            hourglass.Points.Add(new Point(x0 + cw, top));
            _canvas.Children.Add(hourglass);
        }
    }

    /// <summary>Beschriftung oben, darunter die Wellenform der Tonspur (sofern vorhanden und berechnet).</summary>
    private UIElement BuildClipContent(TimelineClip clip, MediaAsset asset, UIElement label, double width)
    {
        var grid = new Grid { IsHitTestVisible = false };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(WaveHeight) });
        grid.Children.Add(label);

        if (asset.HasAudio && WaveformProvider?.Invoke(asset.Id) is { } wave && width > 4)
        {
            var shape = BuildWaveform(wave, clip, width - 2, WaveHeight - 4);
            shape.Opacity = clip.AudioMuted ? 0.3 : 0.85;
            Grid.SetRow(shape, 1);
            grid.Children.Add(shape);
        }
        else if (asset.HasAudio)
        {
            // Noch nicht berechnet: dezente Mittellinie als Platzhalter für die Tonspur.
            var line = new Rectangle { Height = 1, Fill = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
            Grid.SetRow(line, 1);
            grid.Children.Add(line);
        }
        return grid;
    }

    private static Polygon BuildWaveform(Waveform wave, TimelineClip clip, double width, double height)
    {
        int columns = (int)Math.Clamp(width / 2, 1, 3000);
        var levels = wave.Sample(clip.SourceIn, clip.SourceOut, columns);
        double mid = height / 2, step = width / columns;
        var poly = new Polygon
        {
            Fill = new SolidColorBrush(Color.FromArgb(230, 235, 240, 255)),
            Margin = new Thickness(1, 2, 1, 2),
            IsHitTestVisible = false,
        };
        // Obere Hüllkurve von links nach rechts, untere zurück; mindestens 1 px, damit Stille sichtbar bleibt.
        for (int i = 0; i < columns; i++)
        {
            double a = Math.Max(0.5, levels[i] * mid);
            poly.Points.Add(new Point(i * step, mid - a));
            poly.Points.Add(new Point((i + 1) * step, mid - a));
        }
        for (int i = columns - 1; i >= 0; i--)
        {
            double a = Math.Max(0.5, levels[i] * mid);
            poly.Points.Add(new Point((i + 1) * step, mid + a));
            poly.Points.Add(new Point(i * step, mid + a));
        }
        return poly;
    }

    private void UpdatePlayhead()
    {
        double x = X(_playhead);
        Canvas.SetLeft(_playheadLine, x - 1);
        Canvas.SetLeft(_playheadHandle, x);
        Canvas.SetTop(_playheadHandle, 0);
    }

    // ---------- Maus ----------

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_timeline is null) return;
        var pt = e.GetCurrentPoint(_canvas);
        if ((pt.Properties.IsLeftButtonPressed || pt.Properties.IsRightButtonPressed) && HitMarker(pt.Position) is { } marker)
        {
            Focus(FocusState.Pointer);
            SelectMarker(marker.Id);
            if (pt.Properties.IsRightButtonPressed && MarkerMenuProvider?.Invoke(marker) is { } markerMenu)
                markerMenu.ShowAt(_canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pt.Position });
            e.Handled = true;
            return;
        }
        if (pt.Properties.IsRightButtonPressed && pt.Position.Y >= RulerHeight && HitClip(pt.Position, out var menuClip, out _))
        {
            Select(menuClip.Id);
            if (ClipMenuProvider?.Invoke(menuClip) is { } menu)
                menu.ShowAt(_canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pt.Position });
            e.Handled = true;
            return;
        }
        if (!pt.Properties.IsLeftButtonPressed) return;
        var p = pt.Position;
        Focus(FocusState.Pointer);
        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;

        if (p.Y >= RulerHeight && HitClip(p, out var clip, out var edge))
        {
            Select(clip.Id);
            _dragClip = clip;
            _dragTrack = clip.Track;
            _dragStart = clip.Start;
            _grabOffset = T(p.X) - clip.Start;
            _mode = edge switch { < 0 => DragMode.TrimLeft, > 0 => DragMode.TrimRight, _ => DragMode.Move };
            _dragEdge = _mode == DragMode.TrimLeft ? clip.Start : clip.End;
            return;
        }

        if (p.Y >= RulerHeight) Select(null);
        SelectMarker(null);
        _mode = DragMode.Scrub;
        Scrub(p.X);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        switch (_mode)
        {
            case DragMode.None:
                ProtectedCursor = InputSystemCursor.Create(
                    HitMarker(p) is not null ? InputSystemCursorShape.Hand
                    : p.Y >= RulerHeight && HitClip(p, out _, out var edge) && edge != 0
                        ? InputSystemCursorShape.SizeWestEast
                        : InputSystemCursorShape.Arrow);
                return;
            case DragMode.Scrub:
                Scrub(p.X);
                break;
            case DragMode.Move when _dragClip is { } c && _clipVisuals.TryGetValue(c.Id, out var v):
            {
                var start = SnapMove(T(p.X) - _grabOffset, c);
                _dragStart = start < TimeSpan.Zero ? TimeSpan.Zero : start;
                _dragTrack = TrackFromY(p.Y);
                if (!Timeline.Accepts(_dragTrack, _timeline!.GetAsset(c.AssetId).Kind))
                    _dragTrack = c.Track; // Audio bleibt auf A1, Video/Bild auf V1/V2
                bool ok = _timeline.CanMoveTo(c.Id, _dragTrack, _dragStart);
                Canvas.SetLeft(v, X(_dragStart));
                Canvas.SetTop(v, TrackY(_dragTrack) + 2);
                v.Opacity = ok ? 0.85 : 0.45;
                break;
            }
            case DragMode.TrimLeft or DragMode.TrimRight when _dragClip is { } c && _clipVisuals.TryGetValue(c.Id, out var v):
            {
                _dragEdge = SnapTime(T(p.X), c.Id);
                if (_mode == DragMode.TrimLeft)
                {
                    var s = _dragEdge > c.End - Timeline.MinClipDuration ? c.End - Timeline.MinClipDuration : _dragEdge;
                    Canvas.SetLeft(v, X(s));
                    v.Width = Math.Max(2, X(c.End) - X(s));
                }
                else
                {
                    var end = _dragEdge < c.Start + Timeline.MinClipDuration ? c.Start + Timeline.MinClipDuration : _dragEdge;
                    v.Width = Math.Max(2, X(end) - X(c.Start));
                }
                break;
            }
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var mode = _mode;
        var clip = _dragClip;
        _mode = DragMode.None;
        _dragClip = null;
        _canvas.ReleasePointerCapture(e.Pointer);
        if (_timeline is null || clip is null) return;

        bool changed = mode switch
        {
            DragMode.Move => _timeline.MoveClip(clip.Id, _dragTrack, _dragStart),
            DragMode.TrimLeft => _timeline.TrimStart(clip.Id, _dragEdge),
            DragMode.TrimRight => _timeline.TrimEnd(clip.Id, _dragEdge),
            _ => false,
        };
        if (mode == DragMode.Move && !changed && (_dragTrack != clip.Track || _dragStart != clip.Start))
            EditRejected?.Invoke(this, "Die Zielposition ist bereits belegt.");
        if (!changed) Rebuild(); // Vorschau-Verschiebung zurücksetzen
    }

    private void CancelDrag()
    {
        if (_mode is DragMode.Move or DragMode.TrimLeft or DragMode.TrimRight) Rebuild();
        _mode = DragMode.None;
        _dragClip = null;
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_canvas);
        int delta = pt.Properties.MouseWheelDelta;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl)
        {
            // Zoom um die Mausposition: die Zeit unter dem Zeiger bleibt stehen.
            var anchor = T(pt.Position.X);
            double viewX = pt.Position.X - _scroll.HorizontalOffset;
            PixelsPerSecond = _pps * (delta > 0 ? 1.25 : 0.8);
            _scroll.UpdateLayout();
            _scroll.ChangeView(Math.Max(0, X(anchor) - viewX), null, null, true);
        }
        else
        {
            _scroll.ChangeView(Math.Max(0, _scroll.HorizontalOffset - delta), null, null, true);
        }
        e.Handled = true;
    }

    // ---------- Drag & Drop aus dem Medienpool ----------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (DraggedEffect(e) is { } tool)
        {
            var p = e.GetPosition(_canvas);
            if (EffectTarget(p) is { } target)
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                e.DragUIOverride.Caption = EffectCaption(tool, target.Clip, target.AtHead);
                ShowDropHint(target.Clip, ClipEffects.DependsOnSide(tool) ? target.AtHead : null);
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.DragUIOverride.Caption = "Auf einen Clip in der Timeline ziehen";
                HideDropHint();
            }
            return;
        }
        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = TrackFromY(e.GetPosition(_canvas).Y) switch
            {
                Timeline.OverlayTrack => "Auf V2 (Overlay) legen",
                Timeline.AudioTrack => "Auf A1 (Audio) legen",
                _ => "Auf V1 legen",
            };
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        HideDropHint();
        if (!e.DataView.Contains(StandardDataFormats.Text)) return;
        var p = e.GetPosition(_canvas);
        if (DraggedEffect(e) is { } effect)
        {
            if (EffectTarget(p) is { } target)
                EffectDropped?.Invoke(this, new EffectDroppedEventArgs(target.Clip.Id, effect, target.AtHead));
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            var text = await e.DataView.GetTextAsync();
            if (text.StartsWith(DragPrefix, StringComparison.Ordinal) && Guid.TryParse(text[DragPrefix.Length..], out var id))
                AssetDropped?.Invoke(this, new AssetDroppedEventArgs(id, TrackFromY(p.Y), SnapTime(T(p.X), null)));
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ---------- Effekte ablegen ----------

    /// <summary>
    /// Wird vom Medienpool beim Start eines Effekt-Drags gesetzt und an dessen Ende gelöscht. Rückfallebene, falls
    /// die Eigenschaft im DataPackage beim Ziel nicht ankommt.
    /// </summary>
    public EffectTool? PendingEffectDrag { get; set; }

    private EffectTool? DraggedEffect(DragEventArgs e)
    {
        try
        {
            if (e.DataView.Properties.TryGetValue(EffectDragProperty, out var v) && v is string name
                && Enum.TryParse<EffectTool>(name, out var tool))
                return tool;
        }
        catch
        {
            // Eigenschaften nicht lesbar -> Rückfallebene
        }
        return e.DataView.Contains(StandardDataFormats.Text) ? PendingEffectDrag : null;
    }

    /// <summary>Clip unter dem Punkt (ganze Fläche, ohne Kantengriffe) und ob die vordere Hälfte getroffen ist.</summary>
    private (TimelineClip Clip, bool AtHead)? EffectTarget(Point p)
    {
        if (_timeline is null || p.Y < RulerHeight) return null;
        int track = TrackFromY(p.Y);
        double y = TrackY(track);
        if (p.Y < y || p.Y > y + TrackHeight) return null;
        var t = T(p.X);
        var clip = _timeline.GetClips(track).FirstOrDefault(c => c.Contains(t));
        if (clip is null) return null;
        return (clip, t < clip.Start + TimeSpan.FromTicks(clip.Duration.Ticks / 2));
    }

    private string EffectCaption(EffectTool tool, TimelineClip clip, bool atHead)
    {
        var asset = _timeline!.GetAsset(clip.AssetId);
        bool video = ClipEffects.IsVideoTool(tool);
        if (video && !asset.HasVideo) return "Videoeffekt: nur auf Clips mit Bild (V1/V2)";
        if (!video && !asset.HasAudio) return "Toneffekt: dieser Clip hat keinen Ton";
        return tool switch
        {
            EffectTool.Crossfade => atHead ? "Überblendung vom vorherigen Clip" : "Überblendung zum nächsten Clip",
            EffectTool.FadeBlack => atHead ? "Aus Schwarz einblenden" : "Nach Schwarz abblenden",
            EffectTool.AudioFade => atHead ? "Ton einblenden" : "Ton ausblenden",
            _ => ClipEffects.ToolName(tool),
        };
    }

    /// <summary>Markiert die Zielfläche: ganze Clip-Fläche oder die vordere/hintere Hälfte.</summary>
    private void ShowDropHint(TimelineClip clip, bool? head)
    {
        double x0 = X(clip.Start), w = X(clip.Duration);
        if (head is { } h)
        {
            w /= 2;
            if (!h) x0 += w;
        }
        _dropHint.Width = Math.Max(2, w);
        _dropHint.Height = TrackHeight - 4;
        Canvas.SetLeft(_dropHint, x0);
        Canvas.SetTop(_dropHint, TrackY(clip.Track) + 2);
        _dropHint.Visibility = Visibility.Visible;
    }

    private void HideDropHint() => _dropHint.Visibility = Visibility.Collapsed;

    // ---------- Hilfen ----------

    private void Select(Guid? id)
    {
        if (_selected == id) return;
        _selected = id;
        Rebuild();
        SelectionChanged?.Invoke(this, id);
    }

    private void SelectMarker(Guid? id)
    {
        if (_selectedMarker == id && id is null) return;
        _selectedMarker = id;
        Rebuild();
        MarkerClicked?.Invoke(this, id);
    }

    private void Scrub(double x)
    {
        var t = Timecode.SnapToFrame(T(Math.Max(0, x)), FrameRate);
        Playhead = t;
        PlayheadScrubbed?.Invoke(this, t);
    }

    /// <summary>Clip unter dem Punkt; edge = -1 linke Kante, +1 rechte Kante, 0 Mitte.</summary>
    private bool HitClip(Point p, out TimelineClip clip, out int edge)
    {
        clip = null!;
        edge = 0;
        if (_timeline is null) return false;
        int track = TrackFromY(p.Y);
        double y = TrackY(track);
        if (p.Y < y || p.Y > y + TrackHeight) return false;

        foreach (var c in _timeline.GetClips(track))
        {
            double l = X(c.Start), r = X(c.End);
            double grab = Math.Min(EdgeGrab, (r - l) / 3);
            if (p.X < l - grab || p.X > r + grab) continue;
            clip = c;
            edge = p.X <= l + grab ? -1 : p.X >= r - grab ? 1 : 0;
            return true;
        }
        return false;
    }

    private TimeSpan SnapMove(TimeSpan start, TimelineClip c)
    {
        var snappedStart = SnapTime(start, c.Id);
        if (snappedStart != Timecode.SnapToFrame(start, FrameRate)) return snappedStart;
        var end = start + c.Duration;
        var snappedEnd = SnapTime(end, c.Id);
        return snappedEnd - c.Duration;
    }

    private TimeSpan SnapTime(TimeSpan t, Guid? ignore)
    {
        var framed = Timecode.SnapToFrame(t < TimeSpan.Zero ? TimeSpan.Zero : t, FrameRate);
        // Einrasten auch am Abspielkopf und an Markern.
        TimeSpan[] extra = _markers is { Count: > 0 } ? [_playhead, .. _markers.All.Select(m => m.Time)] : [_playhead];
        return _timeline?.Snap(framed, TimeSpan.FromSeconds(SnapPixels / _pps), ignore, extra) ?? framed;
    }

    /// <summary>Spuren von oben nach unten: V2, V1, A1.</summary>
    private static readonly int[] RowOrder = [Timeline.OverlayTrack, Timeline.MainTrack, Timeline.AudioTrack];

    private static double TrackY(int track) => RulerHeight + Array.IndexOf(RowOrder, track) * (TrackHeight + TrackGap);

    private static int TrackFromY(double y)
    {
        int row = (int)Math.Floor((y - RulerHeight + TrackGap / 2) / (TrackHeight + TrackGap));
        return RowOrder[Math.Clamp(row, 0, RowOrder.Length - 1)];
    }
    private double X(TimeSpan t) => t.TotalSeconds * _pps;
    private TimeSpan T(double x) => TimeSpan.FromSeconds(Math.Max(0, x) / _pps);

    private void Place(UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        _canvas.Children.Add(e);
    }

    private static Border TrackHeader(string name, string subtitle, string colorKey)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Opacity = 0.7 });
        return new Border
        {
            Height = TrackHeight,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 0, 6, 0),
            Background = ThemeBrush("ControlFillColorSecondaryBrush"),
            BorderBrush = Brush(colorKey, Colors.Gray),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Child = panel,
        };
    }

    private static Brush ThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b ? b : new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));

    private static Color ThemeColor(string key, Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var v)
            ? v switch { SolidColorBrush b => b.Color, Color c => c, _ => fallback }
            : fallback;

    private static SolidColorBrush Brush(string key, Color fallback) => new(ThemeColor(key, fallback));

    private static Color Lighten(Color c, double amount) => Color.FromArgb(c.A,
        (byte)(c.R + (255 - c.R) * amount), (byte)(c.G + (255 - c.G) * amount), (byte)(c.B + (255 - c.B) * amount));
}
