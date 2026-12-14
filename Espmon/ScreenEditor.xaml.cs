using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Runtime.Versioning;

using Espmon.Service;
// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Espmon;

[WinRT.GeneratedBindableCustomProperty]
public partial record IntervalOption(string Display, int Milliseconds);

[WinRT.GeneratedBindableCustomProperty]
public static partial class IntervalOptions
{
    public static IReadOnlyList<IntervalOption> All { get; } = new List<IntervalOption>
    {
        new("10 Hz", 100),
        new("5 Hz", 200),
        new("1 Hz", 1000),
    };
}
[SupportedOSPlatform("windows")]
public sealed partial class ScreenEditor : UserControl, INotifyPropertyChanged
{
 
    void CollapseAll()
    {
        topLabelEditorPanel.Visibility = Visibility.Collapsed;
        topValue1EditorPanel.Visibility = Visibility.Collapsed;
        topValue2EditorPanel.Visibility = Visibility.Collapsed;
        topValue1BarEditorPanel.Visibility = Visibility.Collapsed;
        topValue2BarEditorPanel.Visibility = Visibility.Collapsed;

        bottomLabelEditorPanel.Visibility = Visibility.Collapsed;
        bottomValue1EditorPanel.Visibility = Visibility.Collapsed;
        bottomValue2EditorPanel.Visibility = Visibility.Collapsed;
        bottomValue1BarEditorPanel.Visibility = Visibility.Collapsed;
        bottomValue2BarEditorPanel.Visibility = Visibility.Collapsed;
    }
    public ScreenEditor()
    {
        InitializeComponent();
        CollapseAll();
    }
    public static readonly DependencyProperty ScalingModeProperty =
       DependencyProperty.Register(
           nameof(ScalingMode),
           typeof(ScreenViewScalingMode),
           typeof(ScreenEditor),
           new PropertyMetadata(ScreenViewScalingMode.DpiAware, OnScalingModeChanged));
    public ScreenViewScalingMode ScalingMode
    {
        get => (ScreenViewScalingMode)GetValue(ScalingModeProperty);
        set => SetValue(ScalingModeProperty, value);
    }
    private static void OnScalingModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScreenEditor editor)
        {
            editor.screenView.ScalingMode = (ScreenViewScalingMode)e.NewValue;
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public static readonly DependencyProperty ControllerProperty =
        DependencyProperty.Register(
            nameof(Controller),
            typeof(ScreenEditController),
            typeof(ScreenEditor),
            new PropertyMetadata(null, OnControllerChanged));

    /// <summary>The selected screen's draft, lock state and preview.</summary>
    public ScreenEditController? Controller
    {
        get => (ScreenEditController?)GetValue(ControllerProperty);
        set => SetValue(ControllerProperty, value);
    }

    /// <summary>The draft being edited (bound by the property panels).</summary>
    public ScreenDefinition? Screen => Controller?.Draft;

    EditSession? _session;
    byte[]? _shownFormat;

    private static void OnControllerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (ScreenEditor)d;
        if (e.OldValue is ScreenEditController old)
        {
            old.PropertyChanged -= editor.Controller_PropertyChanged;
            old.PreviewUpdated -= editor.Controller_PreviewUpdated;
            old.PreviewCleared -= editor.Controller_PreviewCleared;
            old.Draft.PropertyChanged -= editor.Draft_PropertyChanged;
        }
        if (e.NewValue is ScreenEditController ctl)
        {
            ctl.PropertyChanged += editor.Controller_PropertyChanged;
            ctl.PreviewUpdated += editor.Controller_PreviewUpdated;
            ctl.PreviewCleared += editor.Controller_PreviewCleared;
            ctl.Draft.PropertyChanged += editor.Draft_PropertyChanged;
        }
        editor.AttachSession(e.NewValue is ScreenEditController c ? c.Session : null);
        editor.Notify(nameof(Screen));
        editor.SyncInterval();
    }

    private void Controller_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScreenEditController.Session)) AttachSession(Controller?.Session);
        if (e.PropertyName == nameof(ScreenEditController.Name)) SyncInterval();
    }

    private void Draft_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == null || e.PropertyName == nameof(ScreenDefinition.Interval)) SyncInterval();
    }

    private void AttachSession(EditSession? session)
    {
        if (_session != null) _session.PropertyChanged -= Session_PropertyChanged;
        _session = session;
        if (_session != null) _session.PropertyChanged += Session_PropertyChanged;
        NotifySessionState();
    }

    private void Session_PropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifySessionState();

    private void NotifySessionState()
    {
        Notify(nameof(IsLockedElsewhere));
        Notify(nameof(IsReadOnly));
        Notify(nameof(LockMessage));
        Notify(nameof(IsEditable));
        Notify(nameof(HasValidationMessage));
        Notify(nameof(ValidationMessage));
    }

    /// <summary>Someone else is editing this screen.</summary>
    public bool IsLockedElsewhere => _session?.IsLockedElsewhere == true;
    /// <summary>Someone else is editing this screen, or this account may only view.</summary>
    public bool IsReadOnly => _session != null && (_session.IsLockedElsewhere || _session.IsViewOnly);
    public bool IsEditable => _session != null && !_session.IsLockedElsewhere && !_session.IsViewOnly;
    public string LockMessage => _session?.IsViewOnly == true
        ? "You can view this screen but not change it. Ask someone who can edit Espmon on this PC to add you."
        : $"This screen is being edited in another Espmon window{(string.IsNullOrEmpty(_session?.LockOwner) ? "" : $" ({_session!.LockOwner})")}. It will unlock when they finish.";
    public bool HasValidationMessage => _session?.ValidationMessage != null;
    public string ValidationMessage => _session?.ValidationMessage ?? string.Empty;

    private void Controller_PreviewUpdated(ScreenFormat format, ScreenData data)
    {
        // Redraw the layout only when it actually changed, like a device does.
        var bytes = new byte[format.SizeOfStruct];
        format.TryWrite(bytes, out _);
        if (_shownFormat == null || !bytes.AsSpan().SequenceEqual(_shownFormat))
        {
            _shownFormat = bytes;
            screenView.ShowScreen(format);
        }
        screenView.ShowData(data);
    }

    private void Controller_PreviewCleared(object? sender, EventArgs e)
    {
        _shownFormat = null;
        screenView.Clear();
    }

    private async void discardButton_Click(object sender, RoutedEventArgs e)
    {
        if (Controller != null) await Controller.DiscardAsync();
    }

    private void SyncInterval()
    {
        var screen = Screen;
        var option = screen == null ? null : IntervalOptions.All.FirstOrDefault(o => o.Milliseconds == screen.Interval);
        if (!Equals(SelectedInterval, option)) SelectedInterval = option;
    }

    public static readonly DependencyProperty SelectedIntervalProperty =
        DependencyProperty.Register(
            nameof(SelectedInterval),
            typeof(IntervalOption),
            typeof(ScreenEditor),
            new PropertyMetadata(null, OnSelectedIntervalChanged));

    public IntervalOption? SelectedInterval
    {
        get => (IntervalOption?)GetValue(SelectedIntervalProperty);
        set => SetValue(SelectedIntervalProperty, value);
    }

    // User picked an item -> write it into the draft
    private static void OnSelectedIntervalChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (ScreenEditor)d;
        if (e.NewValue is IntervalOption opt && editor.Screen is { } screen && screen.Interval != opt.Milliseconds)
        {
            screen.Interval = opt.Milliseconds;
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool _suppressChange = false;
    private void SetHit(ScreenViewHitType hitType)
    {
        CollapseAll();
        switch (hitType)
        {
            case ScreenViewHitType.None: break;
            case ScreenViewHitType.TopLabel:
                topLabelEditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.BottomLabel:
                bottomLabelEditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.TopValue1:
                topValue1EditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.TopValue2:
                topValue2EditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.BottomValue1:
                bottomValue1EditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.BottomValue2:
                bottomValue2EditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.TopValue1Bar:
                topValue1BarEditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.TopValue2Bar:
                topValue2BarEditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.BottomValue1Bar:
                bottomValue1BarEditorPanel.Visibility = Visibility.Visible;
                break;
            case ScreenViewHitType.BottomValue2Bar:
                bottomValue2BarEditorPanel.Visibility = Visibility.Visible;
                break;
        }
    }
    private void screenView_Hit(object sender, ScreenViewHitEventArgs e)
    {
        SetHit(e.HitType);
        _suppressChange = true;
        screenPartComboBox.SelectedIndex = ((int)e.HitType) + 1;
        _suppressChange = false;
    }

    private void screenPartComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if(!_suppressChange && screenPartComboBox.SelectedIndex!=-1)
        {
            SetHit((ScreenViewHitType)(screenPartComboBox.SelectedIndex-1));
        }
    }

    private void ComboBox_Loaded(object sender, RoutedEventArgs e)
    {
        var cb = (ComboBox)sender;
        if (cb.SelectedIndex == -1 && cb.SelectedValue != null)
        {
            try
            {
                var v = cb.SelectedValue;
                //cb.SelectedValue = null;   // clear the un-resolved state
                cb.SelectedValue = v;      // re-apply now that items are realized
            }
            catch
            {

            }
        }
    }
}
