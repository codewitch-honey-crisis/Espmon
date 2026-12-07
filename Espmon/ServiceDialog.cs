using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using System;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace Espmon;

/// <summary>
/// Shown whenever Espmon.Service can't be reached, at startup or later. The
/// app needs the service for everything, so the choices are to start it
/// (elevated, through Espmon.Elevation) or to exit.
/// </summary>
[SupportedOSPlatform("windows")]
sealed partial class ServiceDialog : ContentDialog
{
    readonly Func<Task<bool>> _connect;
    readonly TaskCompletionSource<bool> _result = new();
    readonly TextBlock _status;
    readonly ProgressRing _progress;
    readonly Button _start;
    readonly Button _exit;

    /// <param name="connect">Connects to the service; true once it answers.</param>
    public ServiceDialog(Func<Task<bool>> connect)
    {
        _connect = connect;
        Title = "The Espmon service isn't running";

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };
        _progress = new ProgressRing { IsActive = false, Width = 20, Height = 20, Visibility = Visibility.Collapsed };

        var startContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        startContent.Children.Add(new FontIcon { Glyph = "", FontSize = 16 }); // admin shield
        startContent.Children.Add(new TextBlock { Text = "Start the service", VerticalAlignment = VerticalAlignment.Center });
        _start = new Button { Content = startContent, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        _start.Click += Start_Click;
        _exit = new Button { Content = "Exit" };
        _exit.Click += (_, _) => Finish(false);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_progress);
        buttons.Children.Add(_start);
        buttons.Children.Add(_exit);

        var body = new StackPanel { Spacing = 12, MaxWidth = 440 };
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Espmon does its work in a background service: it reads the hardware sensors, talks to your devices and keeps your screens. " +
                   "The service isn't running right now, so Espmon can't continue.\n\n" +
                   "Starting it needs administrator permission. Once started, it starts by itself with Windows."
        });
        body.Children.Add(_status);
        body.Children.Add(buttons);
        Content = body;

        // Escape closes the dialog; treat that as Exit.
        Closed += (_, _) => _result.TrySetResult(false);
    }

    /// <summary>Shows the dialog. True if the service is now connected, false to exit.</summary>
    public async Task<bool> ShowForResultAsync()
    {
        _ = ShowAsync();
        return await _result.Task;
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Starting the service...");
        try
        {
            await Elevator.StartServiceAsync();
            // It takes a moment after "running" before the service answers.
            for (var i = 0; i < 20; i++)
            {
                if (await _connect())
                {
                    Finish(true);
                    return;
                }
                await Task.Delay(500);
            }
            SetBusy(false, "The service started, but Espmon couldn't reach it. Try again, or check the \"Espmon Service\" entry in Services.");
        }
        catch (OperationCanceledException)
        {
            SetBusy(false, "Administrator permission is needed to start the service.");
        }
        catch (Exception ex)
        {
            SetBusy(false, $"The service couldn't be started: {ex.Message}");
        }
    }

    void SetBusy(bool busy, string status)
    {
        _status.Text = status;
        _status.Foreground = busy
            ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        _progress.IsActive = busy;
        _progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _start.IsEnabled = !busy;
        _exit.IsEnabled = !busy;
    }

    void Finish(bool connected)
    {
        _result.TrySetResult(connected);
        Hide();
    }
}
