using Espmon.Service;

using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;

using Windows.System;

namespace Espmon;

[SupportedOSPlatform("windows")]
public sealed partial class MainWindow : Window
{
    bool _started;
    bool _closeConfirmed;
    ServiceDialog? _serviceDialog;

    public MainWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "espmon.ico");
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.SetIcon(iconPath);
        appWindow.Closing += AppWindow_Closing;

        ViewModel = new MainViewModel { ConfirmDiscard = ConfirmAsync };
        ViewModel.ServiceLost += async (_, _) => await EnsureServiceAsync();
        ViewModel.DeviceScreenChanged += format =>
        {
            if (format is { } f) currentScreenView.ShowScreen(f);
            else currentScreenView.Clear();
        };
        ViewModel.DeviceDataChanged += data => currentScreenView.ShowData(data);
        ViewModel.Log.CollectionChanged += Log_CollectionChanged;
        HideAllSecondaryPanels();
        // Connect once the content is loaded: the service dialog needs a XamlRoot.
        navView.Loaded += NavView_Loaded;
    }

    public MainViewModel ViewModel { get; }

    // ---- service connection ---------------------------------------------------

    private async void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        await EnsureServiceAsync();
    }

    /// <summary>
    /// Connects to the service. If it isn't running, explains that and offers
    /// to start it (elevated) or exit. The app can't do anything without it.
    /// </summary>
    private async Task EnsureServiceAsync()
    {
        if (_serviceDialog != null) return; // already asking
        // A restarting service takes a moment to come back; don't pop the dialog for that.
        for (var i = 0; i < 3; i++)
        {
            if (await ViewModel.ConnectAsync()) return;
            await Task.Delay(500);
        }
        _serviceDialog = new ServiceDialog(ViewModel.ConnectAsync) { XamlRoot = Content.XamlRoot };
        var connected = await _serviceDialog.ShowForResultAsync();
        _serviceDialog = null;
        if (!connected) Application.Current.Exit();
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || !ViewModel.IsConnected) return;
        // Save pending edits and release locks before going; an invalid edit needs a decision.
        args.Cancel = true;
        if (!await ViewModel.FinishEditingAsync())
        {
            if (!await ConfirmAsync("Some changes can't be saved because something in them isn't valid. Discard them and exit?")) return;
            await ViewModel.DiscardAllAsync();
        }
        _closeConfirmed = true;
        Close();
    }

    private async void Window_Closed(object sender, WindowEventArgs args)
    {
        await ViewModel.ShutdownAsync();
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Unsaved changes",
            Content = message,
            PrimaryButtonText = "Discard",
            CloseButtonText = "Keep editing",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---- navigation -----------------------------------------------------------

    private void Log_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add && e.Action != NotifyCollectionChangedAction.Replace) return;
        if (openFlashLogScroller.Visibility == Visibility.Visible) openFlashLogScroller.ChangeView(null, openFlashLogScroller.ScrollableHeight, null);
        else if (openLogScroller.Visibility == Visibility.Visible) openLogScroller.ChangeView(null, openLogScroller.ScrollableHeight, null);
    }

    private string? lastInvokedTag = null;

    private void ShowPanel(string? tag)
    {
        screensPanel.Visibility = tag == "screens" ? Visibility.Visible : Visibility.Collapsed;
        devicesPanel.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        providersPanel.Visibility = tag == "providers" ? Visibility.Visible : Visibility.Collapsed;
        settingsPanel.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        ViewModel.SetScreensVisible(tag == "screens");
    }

    private void HideAllSecondaryPanels() => ShowPanel(null);

    private async void navView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        // The built-in Settings item (the gear at the bottom) has no tag of ours
        var tag = args.IsSettingsInvoked ? "settings" : args.InvokedItemContainer?.Tag?.ToString();
        // Clicking the open page again closes it, as before.
        if (tag == lastInvokedTag)
        {
            lastInvokedTag = null;
            HideAllSecondaryPanels();
            return;
        }
        lastInvokedTag = tag;
        ShowPanel(tag);
        if (tag == "devices") await ViewModel.RefreshDevicesAsync();
    }

    private void navView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        if (args.DisplayMode == NavigationViewDisplayMode.Compact || args.DisplayMode == NavigationViewDisplayMode.Minimal)
        {
            HideAllSecondaryPanels();
        }
    }

    private void navView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => ShowPanel(lastInvokedTag);

    private void navView_PaneOpening(NavigationView sender, object args) => ShowPanel(lastInvokedTag);

    // ---- settings ---------------------------------------------------------------

    private async void forgetBrowsersButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Forget all browsers?",
            Content = "Every phone and browser paired with Espmon will have to pair again, with a new code.",
            PrimaryButtonText = "Forget",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await ViewModel.ForgetBrowsersAsync();
    }

    // ---- screens ----------------------------------------------------------------

    private void screenItemList_Loaded(object sender, RoutedEventArgs e)
    {
        screenItemList.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(CommitFocusBeforeSelect), handledEventsToo: true);
    }

    // Moving focus first makes a half-typed rename commit before the selection changes.
    // Presses on a row's buttons (export, delete) are left alone: pressing a button
    // focuses it, and taking focus away mid-press cancels the click, which is why those
    // buttons did nothing. The button taking focus already commits a rename.
    private void CommitFocusBeforeSelect(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        var focused = FocusManager.GetFocusedElement(screenItemList.XamlRoot) as FrameworkElement;
        if (focused is not null && focused != screenItemList) screenItemList.Focus(FocusState.Pointer);
    }

    private bool IsInsideButton(DependencyObject? element)
    {
        for (; element != null && element != screenItemList; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return true;
        }
        return false;
    }

    private async void screenNewButton_Click(object sender, RoutedEventArgs e) => await ViewModel.NewScreenAsync();

    private async void screenDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is ScreenListEntry entry) await ViewModel.DeleteScreenAsync(entry);
    }

    private void screenNameDisplay_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var display = (TextBlock)sender;
        var grid = (Grid)display.Parent;
        var textBox = (TextBox)grid.FindName("screenNameEdit");
        textBox.Text = ((ScreenListEntry)display.DataContext).Name;
        display.Visibility = Visibility.Collapsed;
        textBox.Visibility = Visibility.Visible;
        textBox.SelectAll();
        textBox.Focus(FocusState.Keyboard);
    }

    private void screenNameEdit_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is FileNameTextBox box && box.IsFileNameValid)
        {
            e.Handled = true;
            CommitScreenRename(box);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            EndRename((TextBox)sender, "screenNameDisplay");
        }
    }

    private void screenNameEdit_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FileNameTextBox box && box.Visibility == Visibility.Visible) CommitScreenRename(box);
    }

    private async void CommitScreenRename(TextBox textBox)
    {
        var entry = (ScreenListEntry)textBox.DataContext;
        var newName = textBox.Text.Trim();
        EndRename(textBox, "screenNameDisplay");
        if (newName.Length == 0 || newName == entry.Name || ViewModel.IsScreenNameTaken(entry, newName)) return;
        await ViewModel.RenameScreenAsync(entry, newName);
    }

    private void screenNameEdit_Validating(object sender, System.ComponentModel.CancelEventArgs e)
    {
        var box = (FileNameTextBox)sender;
        if (box.DataContext is ScreenListEntry entry && ViewModel.IsScreenNameTaken(entry, box.Text.Trim())) e.Cancel = true;
    }

    private static void EndRename(TextBox textBox, string displayName)
    {
        var grid = (Grid)textBox.Parent;
        textBox.Visibility = Visibility.Collapsed;
        // The editor sits in a nested grid; the label is in the row's grid.
        var row = (Grid)grid.Parent;
        ((TextBlock)row.FindName(displayName)).Visibility = Visibility.Visible;
    }

    private async void screenOpenButton_Click(object sender, RoutedEventArgs e)
    {
        var openPicker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        openPicker.FileTypeFilter.Add(".json");
        openPicker.FileTypeFilter.Add("*");
        var result = await openPicker.PickSingleFileAsync();
        if (result != null) await ViewModel.ImportScreensAsync(result.Path);
    }

    private async void screenSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not ScreenListEntry entry) return;
        var savePicker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = entry.Name
        };
        savePicker.FileTypeChoices.Add("JSON file", new List<string>() { ".json" });
        var result = await savePicker.PickSaveFileAsync();
        if (result != null) await ViewModel.ExportScreenAsync(entry, result.Path);
    }

    private async void screenExportButton_Click(object sender, RoutedEventArgs e)
    {
        var savePicker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "New Export",
        };
        savePicker.FileTypeChoices.Add("JSON file", new List<string>() { ".json" });
        var result = await savePicker.PickSaveFileAsync();
        if (result != null) await ViewModel.ExportAllScreensAsync(result.Path);
    }

    // ---- devices ----------------------------------------------------------------

    private async void openButton_Click(object sender, RoutedEventArgs e) => await ViewModel.ConnectSelectedAsync();

    private void deviceFlashButton_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is SessionEntry entry)
        {
            ViewModel.SelectedSessionEntry = entry;
            ViewModel.ShowFlashPanel();
        }
    }

    private async void flashButton_Click(object sender, RoutedEventArgs e)
    {
        if (flashCombo.SelectedItem is not FirmwareItem board) return;
        await ViewModel.FlashSelectedAsync(board);
        flashCombo.SelectedIndex = -1;
    }

    private async void retryConnectButton_Click(object sender, RoutedEventArgs e) => await ViewModel.ResetSelectedAsync();

    private void deviceNameDisplay_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var display = (TextBlock)sender;
        if (display.DataContext is not SessionEntry { HasDevice: true } entry) return;
        var grid = (Grid)display.Parent;
        var textBox = (TextBox)grid.FindName("deviceNameEdit");
        textBox.Text = entry.DeviceName;
        display.Visibility = Visibility.Collapsed;
        textBox.Visibility = Visibility.Visible;
        textBox.SelectAll();
        textBox.Focus(FocusState.Keyboard);
    }

    private void deviceNameEdit_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is FileNameTextBox box && box.IsFileNameValid)
        {
            e.Handled = true;
            CommitDeviceRename(box);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            EndRename((TextBox)sender, "deviceNameDisplay");
        }
    }

    private void deviceNameEdit_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FileNameTextBox box && box.Visibility == Visibility.Visible) CommitDeviceRename(box);
    }

    private async void CommitDeviceRename(TextBox textBox)
    {
        var entry = (SessionEntry)textBox.DataContext;
        var newName = textBox.Text.Trim();
        EndRename(textBox, "deviceNameDisplay");
        if (newName.Length == 0 || newName == entry.DeviceName || ViewModel.IsDeviceNameTaken(entry, newName)) return;
        await ViewModel.RenameDeviceAsync(entry, newName);
    }

    // Fixed: this used to loop over the screen list's count while indexing the device
    // list, so it compared against the wrong names (or threw) whenever the counts differed.
    private void deviceNameEdit_Validating(object sender, System.ComponentModel.CancelEventArgs e)
    {
        var box = (FileNameTextBox)sender;
        if (box.DataContext is SessionEntry entry && ViewModel.IsDeviceNameTaken(entry, box.Text.Trim())) e.Cancel = true;
    }

    private async void deviceDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is SessionEntry entry) await ViewModel.DeleteDeviceAsync(entry);
    }
}