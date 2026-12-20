using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Material.Icons;
using Skua.Plugin.AuraTracker;
using Skua.Core.Models.Auras;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;

namespace Skua.Plugin.AuraTracker.Views;

/// <summary>
/// One Aura Tracker panel (You or Target) floating over the game. Flash draws above anything inside
/// the main window, so the panel is its own small window owned by it: it stays above the game, minimizes
/// with it and moves with it. Its offset from the main window is remembered.
/// </summary>
public partial class AuraOverlayWindow : Window
{
    private readonly AuraTrackerViewModel? _vm;
    private readonly Window? _owner;
    private readonly SubjectType _subject;
    private PixelPoint _offset;
    // Set by a header press: the window's own moves after it are the user's drag, until the main
    // window moves. BeginMoveDrag drops the pointer capture before the panel moves, and on Windows runs
    // the move loop itself, so the panel's PositionChanged is the one reliable signal of where it went.
    private bool _dragging;
    private bool _placing;
    // The offset is saved once the panel has stopped moving for a moment, not on every pixel.
    private DispatcherTimer? _saveTimer;
    // The list never takes more than this share of the game's height; past it, it scrolls.
    private const double ListShareOfGame = 0.6;

    public AuraOverlayWindow()
    {
        InitializeComponent();
    }

    public AuraOverlayWindow(AuraTrackerViewModel vm, Window owner, SubjectType subject, Control? gameHost = null) : this()
    {
        _vm = vm;
        _owner = owner;
        _gameHost = gameHost;
        _subject = subject;
        DataContext = vm;

        bool self = subject == SubjectType.Self;
        HeaderIcon.Kind = self ? MaterialIconKind.AccountOutline : MaterialIconKind.Crosshairs;
        Rows.ItemsSource = self ? vm.SelfAuras : vm.TargetAuras;
        _offset = LoadOffset();

        Header.PointerPressed += Header_PointerPressed;
        PositionChanged += Self_Moved;
        // The panel grows with its auras: keep it inside the game when it does.
        Resized += (_, _) => { if (!_dragging) Place(); };
        FoldButton.Click += (_, _) =>
        {
            Body.IsVisible = !Body.IsVisible;
            FoldButton.Content = Body.IsVisible ? "–" : "+";
        };
        (self ? vm.SelfAuras : vm.TargetAuras).CollectionChanged += Rows_CollectionChanged;
        vm.PropertyChanged += Vm_PropertyChanged;
        owner.PositionChanged += Owner_Moved;
        owner.Resized += Owner_Resized;
        foreach ((AuraFilter filter, string label) in new[]
                 {
                     (AuraFilter.All, "All"), (AuraFilter.Buffs, "Buffs"),
                     (AuraFilter.Debuffs, "Debuffs"), (AuraFilter.ScrollsAndPotions, "Scrolls & potions")
                 })
        {
            Button chip = new() { Content = label, Tag = filter };
            chip.Classes.Add("chip");
            chip.Click += (_, _) =>
            {
                if (_subject == SubjectType.Self)
                    vm.SelfFilter = filter;
                else
                    vm.TargetFilter = filter;
            };
            Chips.Children.Add(chip);
        }
        UpdateChips();
        UpdateHeader();
    }

    private void UpdateChips()
    {
        if (_vm is null)
            return;
        AuraFilter current = _subject == SubjectType.Self ? _vm.SelfFilter : _vm.TargetFilter;
        foreach (Control c in Chips.Children)
            c.Classes.Set("on", c.Tag is AuraFilter f && f == current);
    }

    // The game's own rectangle inside the main window (the Flash host under the menu bar), in device pixels
    // from the window's top-left. Panels stay inside it; the saved offset is kept, so a panel squeezed in by
    // a small window goes back to its spot when there is room again.
    private readonly Control? _gameHost;

    private PixelRect GameArea()
    {
        double scale = _owner?.RenderScaling ?? 1;
        if (_owner is not null && _gameHost is { IsVisible: true } host && host.Bounds.Width > 50 && host.Bounds.Height > 50
            && host.TranslatePoint(new Point(0, 0), _owner) is { } at)
            return new PixelRect((int)(at.X * scale), (int)(at.Y * scale), (int)(host.Bounds.Width * scale), (int)(host.Bounds.Height * scale));
        return new PixelRect(0, 0, (int)((_owner?.ClientSize.Width ?? 900) * scale), (int)((_owner?.ClientSize.Height ?? 600) * scale));
    }

    // An offset moved inside the game's rectangle, for this panel's current size.
    private PixelPoint Inside(PixelPoint offset)
    {
        if (_vm is { OverlayFreeDrag: true })
            return offset;
        PixelRect area = GameArea();
        double ownScale = RenderScaling;
        int w = (int)(Bounds.Width * ownScale), h = (int)(Bounds.Height * ownScale);
        return new PixelPoint(Math.Clamp(offset.X, area.X, Math.Max(area.X, area.Right - w)),
            Math.Clamp(offset.Y, area.Y, Math.Max(area.Y, area.Bottom - h)));
    }

    public void Place()
    {
        if (_owner is null)
            return;
        PixelRect area = GameArea();
        double ownScale = RenderScaling;
        // Header, filter chips and padding take about 64 px above the list.
        RowsScroll.MaxHeight = Math.Max(120, area.Height / ownScale * ListShareOfGame - 64);
        PixelPoint inside = Inside(_offset);
        int x = inside.X, y = inside.Y;
        _placing = true;
        try
        {
            Position = new PixelPoint(_owner.Position.X + x, _owner.Position.Y + y);
        }
        finally
        {
            _placing = false;
        }
    }

    private PixelPoint DefaultOffset()
    {
        double scale = _owner?.RenderScaling ?? 1;
        int ownerWidth = (int)((_owner?.ClientSize.Width ?? 900) * scale);
        int top = (int)(110 * scale);
        return _subject == SubjectType.Self
            ? new PixelPoint((int)(16 * scale), top)
            : new PixelPoint(Math.Max(0, ownerWidth - (int)((Width + 16) * scale)), top);
    }

    private PixelPoint LoadOffset()
    {
        string saved = _vm?.GetOverlayPosition(_subject) ?? string.Empty;
        string[] parts = saved.Split(',');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
            return new PixelPoint(x, y);
        return DefaultOffset();
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_owner is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        // The fold button and the filter chips are clicks, not drags.
        if (e.Source is Visual v && v.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        _dragging = true;
        BeginMoveDrag(e);
    }

    private void Self_Moved(object? sender, PixelPointEventArgs e)
    {
        if (!_dragging || _placing || _owner is null)
            return;
        _offset = new PixelPoint(e.Point.X - _owner.Position.X, e.Point.Y - _owner.Position.Y);
        _saveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => SaveOffset());
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveOffset()
    {
        _saveTimer?.Stop();
        // A drag may end past the game's edge: the panel goes back inside it, and that spot is the one kept.
        _offset = Inside(_offset);
        Place();
        _vm?.SetOverlayPosition(_subject, string.Create(CultureInfo.InvariantCulture, $"{_offset.X},{_offset.Y}"));
    }

    private void Owner_Moved(object? sender, PixelPointEventArgs e)
    {
        if (_saveTimer?.IsEnabled == true)
            SaveOffset();
        _dragging = false;
        Place();
    }

    private void Owner_Resized(object? sender, WindowResizedEventArgs e) => Place();

    private void Rows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateHeader();

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AuraTrackerViewModel.TargetTitle) or nameof(AuraTrackerViewModel.HasTarget))
            UpdateHeader();
        else if (e.PropertyName is nameof(AuraTrackerViewModel.SelfFilter) or nameof(AuraTrackerViewModel.TargetFilter))
            UpdateChips();
    }

    private void UpdateHeader()
    {
        if (_vm is null)
            return;
        if (_subject == SubjectType.Self)
        {
            HeaderText.Text = "YOU";
            EmptyText.Text = "No auras";
            EmptyText.IsVisible = _vm.SelfAuras.Count == 0;
        }
        else
        {
            HeaderText.Text = _vm.TargetTitle.ToUpperInvariant();
            EmptyText.Text = _vm.HasTarget ? "No auras" : "No target";
            EmptyText.IsVisible = _vm.TargetAuras.Count == 0;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm is not null)
        {
            (_subject == SubjectType.Self ? _vm.SelfAuras : _vm.TargetAuras).CollectionChanged -= Rows_CollectionChanged;
            _vm.PropertyChanged -= Vm_PropertyChanged;
        }
        if (_owner is not null)
        {
            _owner.PositionChanged -= Owner_Moved;
            _owner.Resized -= Owner_Resized;
        }
        if (_saveTimer?.IsEnabled == true)
            SaveOffset();
        PositionChanged -= Self_Moved;
        base.OnClosed(e);
    }
}

/// <summary>Opens or closes the two overlay panels to match the Aura Tracker's "Show over game".</summary>
public static class AuraOverlay
{
    private static AuraOverlayWindow? _self;
    private static AuraOverlayWindow? _target;
    private static Window? _owner;
    private static AuraTrackerViewModel? _vm;
    private static Control? _gameHost;

    public static void Attach(Window owner, AuraTrackerViewModel vm, Control? gameHost = null)
    {
        Detach();
        _owner = owner;
        _vm = vm;
        _gameHost = gameHost;
        vm.PropertyChanged += Vm_PropertyChanged;
        owner.Closed += Owner_Closed;
        Sync();
    }

    /// <summary>Closes the panels and lets go of the main window (the plugin is being unloaded).</summary>
    public static void Detach()
    {
        Close();
        if (_vm is not null)
            _vm.PropertyChanged -= Vm_PropertyChanged;
        if (_owner is not null)
            _owner.Closed -= Owner_Closed;
        _owner = null;
        _vm = null;
        _gameHost = null;
    }

    private static void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AuraTrackerViewModel.ShowOverlay))
            Sync();
        else if (e.PropertyName == nameof(AuraTrackerViewModel.OverlayFreeDrag))
        {
            // Turned off, panels left outside the game go back inside it.
            _self?.Place();
            _target?.Place();
        }
    }

    private static void Owner_Closed(object? sender, EventArgs e) => Close();

    private static void Sync()
    {
        if (_owner is null || _vm is null || !_vm.ShowOverlay)
        {
            Close();
            return;
        }
        if (_self is not null)
            return;
        _self = new AuraOverlayWindow(_vm, _owner, SubjectType.Self, _gameHost);
        _target = new AuraOverlayWindow(_vm, _owner, SubjectType.Target, _gameHost);
        foreach (AuraOverlayWindow w in new[] { _self, _target })
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Place();
            w.Show(_owner);
        }
    }

    private static void Close()
    {
        _self?.Close();
        _target?.Close();
        _self = null;
        _target = null;
    }
}
