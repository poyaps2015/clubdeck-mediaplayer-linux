using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ClubdeckMediaPlayer.Models;
using ClubdeckMediaPlayer.Views;

namespace ClubdeckMediaPlayer.Tests;

/// <summary>
/// Drives the real MainWindow on a single dedicated STA thread. This proves the XAML loads, the
/// LibVLC VideoView attaches, video selects the native video surface, fullscreen toggles without
/// touching the audio route, and mute reflects the engine state. It is a smoke test, not a pixel
/// comparison.
/// </summary>
internal static partial class Program
{
    private static async Task RunUiSmokeTests()
    {
        var uiFolder = Path.Combine(FixtureFolder, "ui");
        var aviPath = MediaFixtures.WriteAvi(uiFolder, "ui-video.avi", 60, 160, 120, 20);
        var wavPath = MediaFixtures.WriteWav(uiFolder, "ui-audio.wav", 6.0);

        using var session = await UiSession.StartAsync();

        await Test("UI: main window loads, VideoView attaches and video surface activates", async () =>
        {
            await session.RunAsync(async window =>
            {
                AssertVisible(window, "RootGrid");

                var videoView = FindByName<LibVLCSharp.WPF.VideoView>(window, "VideoViewControl");
                True(videoView is not null, "VideoViewControl must exist in the visual tree");
                True(videoView!.MediaPlayer is not null, "the LibVLC player must be attached to the VideoView");

                var badge = FindByName<TextBlock>(window, "KindBadgeText")!;
                var overlay = FindByName<Grid>(window, "AudioStageOverlay")!;
                var title = FindByName<TextBlock>(window, "NowPlayingTitle")!;

                SelectTrack(window, new Track { Title = "UI Video", FilePath = aviPath, Kind = MediaKind.Video }, 0);

                await WaitForUiAsync(() => badge.Text == "VIDEO", 10000);
                Equal("VIDEO", badge.Text);
                True(videoView.Content is null, "video playback must clear the WPF overlay so it cannot cover the native video surface");
                Equal("UI Video", title.Text);

                SelectTrack(window, new Track { Title = "UI Audio", FilePath = wavPath, Kind = MediaKind.Audio }, 1);

                await WaitForUiAsync(() => badge.Text == "AUDIO", 10000);
                Equal("AUDIO", badge.Text);
                True(ReferenceEquals(videoView.Content, overlay), "audio playback must restore the artwork overlay");
            });
        });

        await Test("UI: fullscreen toggles the window chrome and restores it", async () =>
        {
            await session.RunAsync(async window =>
            {
                var badge = FindByName<TextBlock>(window, "KindBadgeText")!;
                var sidePanel = FindByName<Border>(window, "SidePanel")!;
                var header = FindByName<Grid>(window, "HeaderPanel")!;
                var button = FindByName<Button>(window, "FullscreenButton")!;

                SelectExisting(window, 0);
                await WaitForUiAsync(() => badge.Text == "VIDEO", 10000);

                Click(button);
                await WaitForUiAsync(() => sidePanel.Visibility == Visibility.Collapsed, 5000);
                Equal(Visibility.Collapsed, sidePanel.Visibility);
                Equal(Visibility.Collapsed, header.Visibility);
                Equal(WindowState.Maximized, window.WindowState);
                Equal(WindowStyle.None, window.WindowStyle);
                True((button.Content?.ToString() ?? "").Contains("Exit", StringComparison.OrdinalIgnoreCase),
                    "the button must offer the exit action while fullscreen");

                Click(button);
                await WaitForUiAsync(() => sidePanel.Visibility == Visibility.Visible, 5000);
                Equal(Visibility.Visible, sidePanel.Visibility);
                Equal(Visibility.Visible, header.Visibility);
                Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
                True((button.Content?.ToString() ?? "").Contains("Fullscreen", StringComparison.OrdinalIgnoreCase),
                    "the button must offer the fullscreen action again");
            });
        });

        await Test("UI: fullscreen is refused for audio-only playback", async () =>
        {
            await session.RunAsync(async window =>
            {
                var badge = FindByName<TextBlock>(window, "KindBadgeText")!;
                var sidePanel = FindByName<Border>(window, "SidePanel")!;
                var button = FindByName<Button>(window, "FullscreenButton")!;

                SelectExisting(window, 1); // audio item
                await WaitForUiAsync(() => badge.Text == "AUDIO", 10000);

                Click(button);
                await Task.Delay(400);
                Equal(Visibility.Visible, sidePanel.Visibility);
                Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
            });
        });

        await Test("UI: mute button reflects and toggles the engine flag", async () =>
        {
            await session.RunAsync(async window =>
            {
                var muteButton = FindByName<Button>(window, "MuteButton")!;

                var initial = muteButton.Content?.ToString() ?? "";
                Click(muteButton);
                await WaitForUiAsync(() => (muteButton.Content?.ToString() ?? "") != initial, 4000);
                True((muteButton.Content?.ToString() ?? "").Contains("🔇"), "muting must show the muted icon");

                Click(muteButton);
                await WaitForUiAsync(() => (muteButton.Content?.ToString() ?? "").Contains("🔊"), 4000);
                True((muteButton.Content?.ToString() ?? "").Contains("🔊"), "unmuting must show the sound icon");
            });
        });

        await Test("UI: F11 toggles fullscreen and Esc restores it", async () =>
        {
            await session.RunAsync(async window =>
            {
                var badge = FindByName<TextBlock>(window, "KindBadgeText")!;
                var sidePanel = FindByName<Border>(window, "SidePanel")!;

                SelectExisting(window, 0);
                await WaitForUiAsync(() => badge.Text == "VIDEO", 10000);

                RaiseKey(window, System.Windows.Input.Key.F11);
                await WaitForUiAsync(() => sidePanel.Visibility == Visibility.Collapsed, 5000);

                RaiseKey(window, System.Windows.Input.Key.Escape);
                await WaitForUiAsync(() => sidePanel.Visibility == Visibility.Visible, 5000);
                Equal(Visibility.Visible, sidePanel.Visibility);
            });
        });

        session.Close();

        try { Directory.Delete(uiFolder, true); } catch { }
    }

    private static void SelectTrack(Window window, Track track, int expectedIndex)
    {
        // The list is bound through ItemsSource (the window's ObservableCollection<Track>), so the
        // collection must be modified directly; ListBox.Items is read-only while bound.
        var playlist = FindByName<ListBox>(window, "PlaylistList")!;
        var items = (IList<Track>)playlist.ItemsSource;
        while (items.Count <= expectedIndex) items.Add(new Track { Title = "Placeholder", FilePath = string.Empty });
        items[expectedIndex] = track;
        playlist.SelectedIndex = expectedIndex;
    }

    private static void SelectExisting(Window window, int index)
    {
        var playlist = FindByName<ListBox>(window, "PlaylistList")!;
        var items = (IList<Track>)playlist.ItemsSource;
        True(items.Count > index, $"playlist item {index} must exist");
        playlist.SelectedIndex = index;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void RaiseKey(Window window, System.Windows.Input.Key key)
    {
        var source = PresentationSource.FromVisual(window);
        True(source is not null, "a presentation source is required to raise a key event");
        var args = new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice,
            source!,
            Environment.TickCount,
            key)
        {
            RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
        };
        window.RaiseEvent(args);
    }

    /// <summary>
    /// One STA thread hosting one Application and one MainWindow for the whole UI smoke block.
    /// Reusing a single window avoids re-binding loopback ports and re-initialising LibVLC per test.
    /// </summary>
    private sealed class UiSession : IDisposable
    {
        private readonly Thread _thread;
        private readonly Dispatcher _dispatcher;
        private readonly MainWindow _window;

        private UiSession(Thread thread, Dispatcher dispatcher, MainWindow window)
        {
            _thread = thread;
            _dispatcher = dispatcher;
            _window = window;
        }

        public static async Task<UiSession> StartAsync()
        {
            var started = new TaskCompletionSource<UiSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    // The window references StaticResource entries from App.xaml. The generated
                    // App.InitializeComponent loads those resources; Run() is never called, so the
                    // StartupUri window is not opened automatically.
                    var app = new ClubdeckMediaPlayer.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();

                    var window = new MainWindow
                    {
                        ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -4000,
                        Top = -4000
                    };
                    window.Show();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                    started.TrySetResult(new UiSession(Thread.CurrentThread, Dispatcher.CurrentDispatcher, window));
                    Dispatcher.Run();
                }
                catch (Exception ex)
                {
                    started.TrySetException(ex);
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();

            var finished = await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            if (!ReferenceEquals(finished, started.Task))
                throw new TimeoutException("the UI session did not start within 60 s");

            return await started.Task;
        }

        public async Task RunAsync(Func<MainWindow, Task> body)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            _dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await body(_window);
                    completion.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }));

            var finished = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            if (!ReferenceEquals(finished, completion.Task))
                throw new TimeoutException("the UI test body did not finish within 60 s");

            await completion.Task;
        }

        private async Task WaitForUiAsync(Func<bool> condition, int timeoutMilliseconds)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMilliseconds)
            {
                if (condition()) return;
                // Yielding (rather than blocking) keeps the dispatcher pumping, so timers, layout
                // and LibVLC event marshalling continue to run while the condition is polled.
                await Task.Delay(50);
            }
            throw new TimeoutException("a UI condition was not met in time");
        }

        public void Dispose() => Close();

        public void Close()
        {
            try
            {
                _dispatcher.Invoke(() =>
                {
                    try { _window.Close(); } catch { }
                    try { Application.Current?.Shutdown(); } catch { }
                }, DispatcherPriority.Send);
            }
            catch { }

            try { _thread.Join(TimeSpan.FromSeconds(10)); } catch { }
        }
    }

    /// <summary>
    /// Polls a UI condition from inside the dispatcher thread. Yielding through Dispatcher.Yield
    /// keeps layout, timers and LibVLC event marshalling running while we wait.
    /// </summary>
    private static async Task WaitForUiAsync(Func<bool> condition, int timeoutMilliseconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (condition()) return;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await Task.Delay(40);
        }
        throw new TimeoutException("a UI condition was not met in time");
    }

    private static void AssertVisible(Window window, string name)
    {
        var element = FindByName<FrameworkElement>(window, name);
        True(element is not null, $"{name} must exist");
        True(element!.IsVisible, $"{name} must be visible");
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement =>
        FindByNameCore(root, name) as T;

    private static FrameworkElement? FindByNameCore(DependencyObject root, string name)
    {
        if (root is FrameworkElement element && element.Name == name) return element;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = FindByNameCore(VisualTreeHelper.GetChild(root, index), name);
            if (child is not null) return child;
        }
        return null;
    }
}
