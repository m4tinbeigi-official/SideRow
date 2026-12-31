using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public partial class MainWindow : Window
{
    private LibVLC engine = null!;
    private MediaPlayer player = null!;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly float[] rates = [0.5f, 0.75f, 1, 1.25f, 1.5f, 2];
    private bool updating, loaded, closed;
    private WindowState previous;
    private int ticks;
    private double lastVolume = 100;
    private bool minimal;
    private bool inFullscreen;
    private double normalWidth = 1180, normalHeight = 706;
    private int? normalX, normalY;
    private bool windowStateTracked;
    private record Track(int Id, string Label)
    {
        public override string ToString() => Label;
    }

    public MainWindow()
    {
        InitializeComponent();
        SetupOverlay();
        ConfigureSmoke();
        SetupPreferences();
        SetupLocalization();
        SetupUpdates();
        SetupDiscordPresence();
        SetupTools();
        if(useHistory) EpisodeEmbedQueue.RecoverUploads();
        if(useHistory && ReplacementJournal.Recover(ReplacementJournal.Root)>0) Notice(T("errors.backupRecovery"));
        CreateEngine();
        SetupFilters();
        SetupStudio();
        SetupTelemetry();
        SetupReactions();
        SetupPlaylist();
        SetupUrlPlayback();
        SetupMiniPlayer();
        SetupRooms();
        SetupLanguages();
        SetupDualSubtitles();
        SetupSubtitleTiming();
        SetupSeason();
        SetupLibrary();
        UpdateSeriesUi();
        SetLoaded(false);
        QuitMenu.Click += (_, _) => Close();
        ToggleMenu.Click += (_, _) => Toggle();
        BackMenu.Click += (_, _) => Seek(player.Time - 10000);
        ForwardMenu.Click += (_, _) => Seek(player.Time + 10000);
        FullMenu.Click += (_, _) => Fullscreen();
        CompactMenu.Click += (_, _) => Minimal();
        MuteMenu.Click += (_, _) => ToggleMute();
        OpenButton.Click += async (_, _) => await Pick(false);
        OpenFolderButton.Click += async (_, _) => await PickFolder();
        WelcomeButton.Click += async (_, _) => await Pick(false);
        SubButton.Click += async (_, _) => await Pick(true);
        foreach (var rate in rates)
        {
            var item = new MenuItem { Header = $"{rate:0.##}×", ToggleType = MenuItemToggleType.Radio,
                GroupName = "Rate", IsChecked = rate == 1 };
            item.Click += (_, _) => SelectRate(rate);
            Speed.Items.Add(item);
        }
        if (OperatingSystem.IsMacOS()) SetupMacWindow();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        SetupPointer();
        Opened += (_, _) => { if (settingsEnabled) RestoreWindowState(); };
        PropertyChanged += (_, e) =>
        {
            if (!windowStateTracked || !settingsEnabled || closed || miniPlayer) return;
            if (e.Property == WindowStateProperty && WindowState is WindowState.Normal or WindowState.Maximized)
            {
                ScheduleSaveSettings(prefs with
                {
                    WindowWidth = normalWidth,
                    WindowHeight = normalHeight,
                    WindowX = normalX,
                    WindowY = normalY,
                    WindowMaximized = WindowState == WindowState.Maximized
                }, 400);
            }
            else if (e.Property == BoundsProperty && WindowState == WindowState.Normal &&
                     Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
            {
                normalWidth = Bounds.Width;
                normalHeight = Bounds.Height;
                normalX = Position.X;
                normalY = Position.Y;
                ScheduleSaveSettings(prefs with
                {
                    WindowWidth = normalWidth,
                    WindowHeight = normalHeight,
                    WindowX = normalX,
                    WindowY = normalY,
                    WindowMaximized = false
                }, 500);
            }
        };
        PositionChanged += (_, e) =>
        {
            if (!windowStateTracked || !settingsEnabled || closed || miniPlayer || WindowState != WindowState.Normal) return;
            normalX = e.Point.X;
            normalY = e.Point.Y;
            ScheduleSaveSettings(prefs with
            {
                WindowWidth = normalWidth,
                WindowHeight = normalHeight,
                WindowX = normalX,
                WindowY = normalY,
                WindowMaximized = false
            }, 500);
        };
        bool stopped = false;
        Closing += async (_, e) =>
        {
            if (stopped) return;
            e.Cancel = true;
            if (closed || replacing) return;
            CancelPendingUpdate();
            CancelAutoCrop();
            urlResolveCts?.Cancel();
            EndUpload();
            SavePlayback();
            CaptureWindowPlacement();
            FlushSettingsSave(force: true);
            closed = true;
            browser.Cancel();
            IsEnabled = false;
            pulse.Stop();
            hashing?.Cancel();
            indexCancel.Cancel();
            if(settingsEnabled) MediaIdentity.Save(IndexPath);
            await DisposeDiscordPresenceAsync();
            SubbsClient.TerminateAllActive();
            peer?.Dispose();
            timer.Stop();
            StopDualSubtitleTimer();
            // VLC may synchronously message its parent HWND during video teardown.
            // Let the dispatcher keep pumping until all native playback threads stop.
            await Task.Yield();
            await Task.Run(player.Stop);
            ReleasePlaybackMedia(player);
            await browser.StopParser();
            Video.MediaPlayer = null;
            stopped = true;
            Close();
        };
        Closed += (_, _) =>
        {
            linkStream?.Dispose();
            player.Dispose();
            engine.Dispose();
            subtitles.Dispose();
            if (OperatingSystem.IsMacOS()) ExitSoon();
        };
    }

    partial void ConfigureSmoke();
    partial void ConfigureTestVideoOutput();

    private static readonly string[] MovieExtensions=[".mkv",".mp4",".mov",".m4v",".webm",".avi",".ts"];
    private static readonly string[] SubtitleExtensions=[".ass",".srt",".ssa",".vtt"];
    private static string[] PickerPatterns(bool subtitles)=>
        (subtitles?SubtitleExtensions:MovieExtensions.Concat(SubtitleExtensions)).Select(ext=>"*"+ext).ToArray();

    private async Task Pick(bool subtitles)
    {
        var items = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = T(subtitles ? "menu.addSubtitleFile" : "app.openFile"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(T(subtitles ? "mediaInfo.subtitles" : "mediaInfo.video"))
                { Patterns = PickerPatterns(subtitles) }]
        });
        if (!closed && items.Count > 0) OpenFiles(items);
    }

    private static bool IsMovie(string path) => !MediaReplacement.Staging(path) && MovieExtensions.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);

    private async Task PickFolder()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
                { Title=T("app.openFolder"), AllowMultiple=false });
            if (!closed && folders.Count>0) await OpenFolder(folders[0].TryGetLocalPath());
        }
        catch (Exception) { Notice(T("errors.folderPickerFailed")); }
    }

    private readonly MovieChooser browser=new();
    private int folderScan;

    private async Task<string?> BrowseMovies(string directory, string[] movies)
    {
        // The VLC surface covers ordinary Avalonia siblings, so use its existing
        // overlay during playback and the welcome grid before the first movie.
        libraryRoot=directory;
        var surface=Video.IsVisible ? Overlay : EmptyState;
        if (browser.Parent is Panel previousPanel) previousPanel.Children.Remove(browser);
        surface.Children.Add(browser);
        WelcomeButton.IsVisible=false;
        FloatingBar.IsVisible=false;
        try { return await browser.Choose(directory,movies); }
        finally
        {
            if (!browser.IsVisible)
            {
                surface.Children.Remove(browser);
                WelcomeButton.IsVisible=true;
                controlsUntil=TimelineSync.Now+3000;
            }
        }
    }
    private async Task OpenFolder(string? directory)
    {
        if (directory==null) { Notice(T("errors.localFolder")); return; }
        int scan=++folderScan;
        browser.Cancel();
        try
        {
            var comparer = StringComparer.Create(System.Globalization.CultureInfo.CurrentCulture,
                System.Globalization.CompareOptions.NumericOrdering | System.Globalization.CompareOptions.IgnoreCase);
            var options=new EnumerationOptions
            {
                RecurseSubdirectories=true,
                IgnoreInaccessible=true,
                // Do not follow links or junctions back into the tree or outside it.
                AttributesToSkip=FileAttributes.ReparsePoint
            };
            var movies=await Task.Run(() => Directory.EnumerateFiles(directory,"*",options)
                .Where(IsMovie).OrderBy(path=>Path.GetRelativePath(directory,path),comparer).ToArray());
            if (closed || scan!=folderScan) return;
            IndexLibrary(movies);
            if (movies.Length==0) { Notice(T("errors.noSupportedVideos")); return; }
            var selected = movies.Length==1 ? movies[0] : await BrowseMovies(directory,movies);
            if (closed || scan!=folderScan || selected==null) return;
            // Let any cancelled folder parse finish before switching the VLC decoder.
            await Task.WhenAll(Task.Delay(100), browser.DrainMetadata());
            if (closed || scan != folderScan || replacing) return;
            var file=await StorageProvider.TryGetFileFromPathAsync(selected);
            if (closed || scan!=folderScan) return;
            if (file==null || !File.Exists(selected)) { Notice(T("errors.fileGone")); return; }
            OpenFiles([file]);
            if (!loaded || movie!=selected || movies.Length==1) return;
            SetLocalQueue(browser.LibraryOrder,selected);
            if (browser.SendSelected)
            {
                ShowInspector(0);
                if(browser.SeasonSelection.Length>0)
                {
                    pendingSeason=new(browser.SeasonSelection,browser.SeasonStart,browser.PreferredOnly);
                    await OfferSeason();
                    return;
                }
                if (epoch!="" && transfer.State is "idle" or "sent")
                {
                    ShowTransfer(transfer);
                    OpenTransferSection();
                    OfferMovie();
                }
                else Notice(T("transfer.finishFirst"));
            }
            else if (browser.PlaySelected)
            {
                if (peer==null) playOnLoad=true;
                else Notice(T("player.pressPlay"));
            }
        }
        catch (Exception) { Notice(T("errors.folderReadFailed")); }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.DragEffects = e.DataTransfer.TryGetFiles() is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var items = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
        if (items is [IStorageFolder folder]) await OpenFolder(folder.TryGetLocalPath());
        else OpenFiles(items);
    }

    private void OpenFiles(IEnumerable<IStorageItem> items)
    {
        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>().Where(File.Exists).Distinct().ToList();
        var movies = paths.Where(IsMovie).ToList();
        var subs = paths.Where(p => SubtitleExtensions.Contains(Path.GetExtension(p),StringComparer.OrdinalIgnoreCase)).ToList();
        if (movies.Count > 1 || (movies.Count == 0 && (!loaded || subs.Count == 0)))
        {
            Banner(T("errors.oneVideo"));
            return;
        }
        try
        {
            if (movies.Count == 0)
            {
                foreach (var path in subs)
                {
                    if(sidecars.Contains(path)) continue;
                    if (!player.AddSlave(MediaSlaveType.Subtitle, new Uri(PlaybackPath(path)).AbsoluteUri, true))
                        throw new IOException("Unable to attach " + Path.GetFileName(path));
                    chooseSubs = false;
                    sidecars.Add(path);
                }
            }
            else
            {
                ReleasePreview();
                var match=Sidecar.Find(movies[0]).Select(s=>s.Path);
                LoadVideo(movies[0],subs.Concat(match).Where(s=>!EmbeddedSubtitleRegistry.Suppressed(movies[0],s)).Distinct(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal).ToArray());
                SetLocalQueue([],movies[0]);
            }
            Banner("");
        }
        catch (Exception ex) { Banner(ErrorText.Describe(ex)); }
    }

    private Media? playbackMedia;

    private void StopVideo()
    {
        if (OperatingSystem.IsMacOS() && player.State is VLCState.Opening or VLCState.Buffering or VLCState.Playing or VLCState.Paused)
        {
            StopVideoOnMac();
            return;
        }
        player.Stop();
        ReleasePlaybackMedia(player);
    }

    private void ReleasePlaybackMedia(MediaPlayer instance)
    {
        if (playbackMedia == null) return;
        // Stop has returned. Drop VLC's reference before our owning wrapper.
        instance.Media = null;
        playbackMedia.Dispose();
        playbackMedia = null;
    }

    private readonly List<string> audioSidecars = [];
    private void LoadVideo(string source, IReadOnlyList<string> subs, PreviewInfo? early = null, bool reloading = false, IReadOnlyList<string>? audios = null, ResolvedUrlMedia? remoteUrl = null)
    {
        if(replacing && !reloading) throw new IOException("Replacement in progress.");
        reloadAt=0;
        closedInRoom="";
        if(!reloading) {resumeReplacement="";operations.ChangeMedia();ResetMatch();HideDrawer();discordLastKnownDuration=0;}
        if(!reloading)
        {
            CancelAutoCrop();
            seekHistory.Clear();
            videoWidth = videoHeight = 0;
            autoCropRanForMovie = false;
            activeSeriesKey = early == null && remoteUrl == null ? SeriesTrackStore.SeriesKey(source) : null;
            activeSeriesTrackPref = useHistory && activeSeriesKey != null
                ? SeriesTrackStore.Load(HistoryRoot, activeSeriesKey)
                : null;
            ApplySeriesCropOrReset();
            SavePlayback();
            ResetPrecision(source, early != null || remoteUrl != null);
            if (remoteUrl == null)
                ClearActiveUrl(broadcastIfHost: peer != null && host && early == null);
            else
            {
                activeUrl = remoteUrl.CanonicalUrl;
                activeUrlTitle = remoteUrl.Title;
                activeUrlDurationMs = remoteUrl.DurationMs;
                activeResolvedUrl = remoteUrl;
            }
        }
        ++folderScan;
        browser.Cancel();
        feedbackMotion.Reset(); wasPlaying=false;
        if (peer != null && !reloading) PauseRoom(notifyGroup: !IsSeries);
        StopVideo();
        if (!reloading) OpenLinkStream(remoteUrl);
        subtitleChoices.Clear();
        chooseAudio=chooseSubs=pending==null;
        if (engineStyle!=style || engineNightMode!=nightMode) CreateEngine();
        SetLoaded(false);
        Video.IsVisible = true;
        EmptyState.IsVisible = false;
        // VideoView can initialize before its native child exists. Bind after layout.
        Video.UpdateLayout();
        if(!replacing || Video.MediaPlayer!=player)
        {
            if(!replacing) Video.MediaPlayer = null;
            Video.MediaPlayer = player;
        }
        if ((OperatingSystem.IsWindows() && player.Hwnd == IntPtr.Zero) ||
            (OperatingSystem.IsMacOS() && player.NsObject == IntPtr.Zero) ||
            (OperatingSystem.IsLinux() && player.XWindow == 0))
        {
            Video.IsVisible = false;
            EmptyState.IsVisible = true;
            throw new IOException("Unable to attach video to this window. Please reopen the file.");
        }
        ConfigureTestVideoOutput();
        var isLocation = early != null || remoteUrl != null;
        var media = new Media(engine, remoteUrl != null && linkStream != null ? linkStream.Address(0) : source, isLocation ? FromType.FromLocation : FromType.FromPath);
        try
        {
            // This stream is loopback only. Verified disk ranges provide the network buffer.
            // Keep VLC's HTTP prefetch small so read-ahead cannot block on a future hole and
            // stall backward seeks inside the already-verified prefix.
            if (early!=null)
            {
                media.AddOption(":network-caching=300");
                media.AddOption(":prefetch-buffer-size=512");
                media.AddOption(":prefetch-read-size=65536");
            }
            else if (remoteUrl != null)
            {
                media.AddOption(":network-caching=1500");
                if (!string.IsNullOrEmpty(remoteUrl.UserAgent))
                    media.AddOption(":http-user-agent=" + remoteUrl.UserAgent);
                if (!string.IsNullOrEmpty(remoteUrl.Referrer))
                    media.AddOption(":http-referrer=" + remoteUrl.Referrer);
                if (!string.IsNullOrEmpty(remoteUrl.AudioStreamUrl))
                    media.AddSlave(MediaSlaveType.Audio, 4, new Uri(linkStream?.Address(1) ?? remoteUrl.AudioStreamUrl));
            }
            // VLC 3's native TS reader can report EOF on resume from start-paused.
            if((remoteUrl == null && (early==null ? source : early.Index>=0 ? queue[early.Index].Name : transfer.Title ?? "").EndsWith(".ts",StringComparison.OrdinalIgnoreCase)) ||
               // It also seeks to the exact time where picture and sound are separate files, as on YouTube. VLC's own
               // MP4 reader starts up to six seconds earlier there.
               linkStream != null || remoteUrl is { AudioStreamUrl: not null } && !remoteUrl.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
               (remoteUrl != null && remoteUrl.StreamUrl.Split('?')[0].EndsWith(".ts", StringComparison.OrdinalIgnoreCase)))
                media.AddOption(":demux=avformat");
            media.AddOption(":start-paused");
            foreach (var path in subs)
                media.AddSlave(MediaSlaveType.Subtitle, 4, new Uri(PlaybackPath(path)));
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var attachedAudios = (audios ?? [])
                .Concat(early == null && remoteUrl == null ? Sidecar.FindAudio(source).Select(a => a.Path) : [])
                .Where(File.Exists)
                .Distinct(pathComparer)
                .ToArray();
            foreach (var audioPath in attachedAudios)
                media.AddSlave(MediaSlaveType.Audio, 4, new Uri(PlaybackPath(audioPath)));
            Title = (remoteUrl != null ? remoteUrl.Title : early==null ? Path.GetFileName(source) : transfer.Title) + " — SideRow";
            ApplyDesiredAudio(player);
            audioSync.ArmReapply();
            SetLoaded(player.Play(media));
            if (!loaded) throw new IOException("VLC could not start playback.");
            playbackMedia = media;
        }
        finally
        {
            if (media != playbackMedia)
            {
                player.Media = null;
                media.Dispose();
            }
        }
        movie = early == null && remoteUrl == null ? source : "";
        OfferButton.IsEnabled = early == null && remoteUrl == null;
        sidecars.Clear();
        sidecars.AddRange(subs);
        audioSidecars.Clear();
        audioSidecars.AddRange((audios ?? []).Concat(early == null && remoteUrl == null ? Sidecar.FindAudio(source).Select(a => a.Path) : [])
            .Where(File.Exists)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
        if(reloading) {ticks=0; return;}
        if(remoteUrl != null)
        {
            hashing?.Cancel();
            identity = UrlPlayback.ComputeUrlIdentity(remoteUrl.CanonicalUrl);
            hashFailed = false;
            nextBeat = 0;
        }
        else if(early==null) Identify();
        else
        {
            hashing?.Cancel();
            identity=early.Hash;
            hashFailed=false;
            nextBeat=0;
        }
        if (epoch!="" && transfer.State is "idle" or "sent") ShowTransfer(transfer);
        ticks = 0;
        NotifyDiscordPresence();
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (closed || e.Handled) return;
        if (chatInputOpen)
        {
            if (e.Key == Key.Escape) { e.Handled = true; CloseChatInput(); }
            return;
        }
        if (e.Key == Key.Escape) WakePointer();
        var focus = (e.Source is Visual visual ? TopLevel.GetTopLevel(visual) : sender as TopLevel)
            ?.FocusManager?.GetFocusedElement();
        if (PlaybackBlocked(e.Source, focus, PopupOpen || !IsEffectivelyEnabled)) return;
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Enter &&
            loaded && Video.IsVisible && !browser.IsVisible && !miniPlayer && InRoom &&
            !InsideInteractiveControl(e.Source) && !InsideInteractiveControl(focus) &&
            !OwnedWindows.Any(w => w != OverlayWindow && w.IsVisible))
        {
            e.Handled = true;
            OpenChatInput();
            return;
        }
        if (OperatingSystem.IsMacOS() && e.Key == Key.F && e.KeyModifiers == DesktopKeys.MacFullscreen)
        {
            e.Handled = true;
            Fullscreen();
            return;
        }
        if (loaded && !browser.IsVisible && e.KeyModifiers == KeyModifiers.None &&
            e.Key is Key.Space or Key.K)
        {
            e.Handled = true;
            if (heldKeys.Add(e.Key) && !operations.Busy) Toggle();
            return;
        }
        if (e.KeyModifiers == DesktopKeys.Interface && e.Key == Key.M)
        {
            e.Handled = true;
            _ = OpenTools(false);
            return;
        }
        if (StudioShortcut(e)) return;
        if (browser.IsVisible)
        {
            if (e.Key==Key.Escape) { e.Handled=true; browser.Cancel(); }
            return;
        }
        if (e.Key == Key.Escape && (minimal || WindowState == WindowState.FullScreen))
        {
            if (WindowState == WindowState.FullScreen) Fullscreen();
            else Minimal();
            e.Handled = true;
            return;
        }
        if (loaded && e.KeyModifiers == DesktopKeys.Interface && e.Key == Key.H)
        {
            e.Handled = true;
            Minimal();
            return;
        }
        if (e.KeyModifiers == DesktopKeys.Primary)
        {
            if (e.Key == Key.O) _ = Pick(false);
            else if (e.Key == Key.U) _ = PromptOpenUrlAsync();
            else if (e.Key == Key.F) _ = PickFolder();
            else if (loaded && e.Key == Key.L) _ = Pick(true);
            else return;
            e.Handled = true;
            return;
        }
        if (!loaded || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {

            case Key.Up: case Key.Down:
                Volume.Value=Math.Clamp(Volume.Value+(e.Key==Key.Up ? 5 : -5),0,200);
                controlsUntil=TimelineSync.Now+2500;
                break;
            case Key.Left: Seek(player.Time - 10000); break;
            case Key.Right: Seek(player.Time + 10000); break;
            case Key.F: case Key.F11: Fullscreen(); break;
            case Key.M: ToggleMute(); break;
            case Key.G: Delay(true,-50); break;
            case Key.H: Delay(true,50); break;
            case Key.J: Delay(false,-50); break;
            case Key.U: Delay(false,50); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Fullscreen()
    {
        if (miniPlayer) ExitMiniPlayer();
        var enter = WindowState != WindowState.FullScreen;
        if (OperatingSystem.IsMacOS())
        {
            WindowState = enter ? WindowState.FullScreen : previous;
            return;
        }
        if (enter) previous = WindowState;
        ApplyFullscreen(enter);
        WindowState = enter ? WindowState.FullScreen : previous;
    }

    private void UpdateControlsVisibility()
    {
        Bar.IsVisible = loaded && !miniPlayer;
        var showBar = loaded && !miniPlayer && (!inFullscreen ? !minimal : Inspector.IsVisible);
        var showStatus = !inFullscreen && !minimal && !miniPlayer && !string.IsNullOrEmpty(banner);
        Controls.IsVisible = showBar || showStatus;
    }

    private void ApplyFullscreen(bool enter)
    {
        minimal = false;
        inFullscreen = enter;
        if (enter) UpdateBanner.IsVisible = false;
        else RefreshUpdateBanner();
        RefreshDiscordBanner();
        RefreshReadyCheckBanner();
        RefreshChatOverlay();
        if (enter) Inspector.IsVisible=false;
        WakePointer();
        if (enter != TopHud.IsVisible)
        {
            // Keep one live menu (including Cocoa bindings) and move just its contents.
            var source = enter ? Header : TopHud;
            var target = enter ? TopHud : Header;
            var content = source.Child;
            source.Child = null;
            // Drain the old root's layout queue while the menu is detached.
            // A pending arrange after reattachment would target the other HWND.
            source.UpdateLayout();
            target.Child = content;
            TopHud.Padding = Header.Padding;
            TopHud.IsVisible = enter;
            topUntil = 0;
            ((TranslateTransform)TopHud.RenderTransform!).Y = -TopHud.Height;
        }
        UpdateSeriesDetailChrome();
        UpdateLibraryButtonVisibility();
        Header.IsVisible = !enter;
        UpdateControlsVisibility();
        FloatingBar.IsVisible = enter;
        controlsUntil = TimelineSync.Now + 3000;
        RestoreFocus();
    }

    private long controlsUntil;

    private void UpdateFullscreenBar(Point point, bool moved, long now)
    {
        if (new Rect(Bounds.Size).Contains(point) &&
            (moved || FloatingBar.Bounds.Contains(point)))
            controlsUntil = now + 3000;
        FloatingBar.IsVisible = EpisodeDrawer.IsVisible || !player.IsPlaying || activeDrag!=null || FloatingBar.IsPointerOver || now < controlsUntil;
    }

    private void SetLoaded(bool value)
    {
        loaded = PlaybackMenu.IsEnabled = AudioMenu.IsEnabled =
            SubButton.IsEnabled = SubTracks.IsEnabled = SubtitleTiming.IsEnabled =
            AspectMenu.IsEnabled = CropMenu.IsEnabled = AutoCropMenu.IsEnabled = ZoomMenu.IsEnabled =
            FullMenu.IsEnabled = CompactMenu.IsEnabled = MiniPlayerMenu.IsEnabled = value;
        UpdateLibraryButtonVisibility();
        UpdateControlsVisibility();
        OnDualSubtitleLoadedChanged(value);
        if (MakeProxyButton != null)
            MakeProxyButton.IsVisible = value && !string.IsNullOrEmpty(movie) && transfer.State is "idle" or "sent";
    }

    private Geometry PlayerIcon(string name) => (Geometry)this.FindResource(name)!;

    private void Minimal()
    {
        if (WindowState == WindowState.FullScreen || miniPlayer) return;
        minimal = !minimal;
        RefreshUpdateBanner();
        RefreshDiscordBanner();
        RefreshReadyCheckBanner();
        RefreshChatOverlay();
        Header.IsVisible = !minimal;
        UpdateSeriesDetailChrome();
        UpdateControlsVisibility();
    }

    private void CaptureWindowPlacement()
    {
        if (!settingsEnabled || !windowStateTracked) return;
        if (miniPlayer && miniSnapshot is { } snap)
        {
            prefs = prefs with
            {
                WindowWidth = snap.Width,
                WindowHeight = snap.Height,
                WindowX = snap.Position.X,
                WindowY = snap.Position.Y,
                WindowMaximized = snap.WindowState == WindowState.Maximized
            };
            return;
        }
        var isMax = WindowState == WindowState.Maximized ||
            (WindowState == WindowState.FullScreen && previous == WindowState.Maximized);
        if (WindowState == WindowState.Normal && Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
        {
            normalWidth = Bounds.Width;
            normalHeight = Bounds.Height;
            normalX = Position.X;
            normalY = Position.Y;
        }
        prefs = prefs with
        {
            WindowWidth = normalWidth,
            WindowHeight = normalHeight,
            WindowX = normalX,
            WindowY = normalY,
            WindowMaximized = isMax
        };
    }

    private void RestoreWindowState()
    {
        var screens = Screens.All
            .Select(s => new ScreenRect(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height, s.Scaling))
            .ToArray();
        var placement = PreferencesStore.ClampWindow(prefs, screens, 1180, 706, MinWidth, MinHeight);
        Width = placement.Width;
        Height = placement.Height;
        if (placement.X is int x && placement.Y is int y)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
        normalWidth = placement.Width;
        normalHeight = placement.Height;
        normalX = placement.X;
        normalY = placement.Y;
        windowStateTracked = true;
        if (placement.Maximized)
            WindowState = WindowState.Maximized;
    }

    private void ToggleMute()
    {
        if (!muted && Volume.Value >= 1)
        {
            lastVolume = Math.Clamp(Volume.Value, 1, 200);
            muted = true;
            Volume.Value = 0;
        }
        else
        {
            muted = false;
            Volume.Value = Math.Clamp(lastVolume, 1, 200);
        }
    }

    private void SelectRate(float rate)
    {
        if (peer != null) Intent("rate", rate:rate);
        else { baseRate = rate; ApplyRate(); NotifyDiscordPresence(); }
        MarkRate();
    }

    private void MarkRate()
    {
        for (int i = 0; i < rates.Length; i++)
            ((MenuItem)Speed.Items[i]!).IsChecked = rates[i] == baseRate;
    }

    private void ApplyRate()
    {
        if (player.SetRate((float)baseRate) != 0)
            Banner(T("errors.speedUnavailable"));
    }

    private void Toggle()
    {
        resumePosition=false;
        WakePointer();
        if (peer != null) { Intent(running ? "pause" : "play"); return; }
        if (player.State == VLCState.Ended) player.Stop();
        if (player.IsPlaying) { player.SetPause(true); ShowAction("pause"); NotifyDiscordPresence(); }
        else if (player.Play()) { ShowAction("play"); NotifyDiscordPresence(); }
    }

    private void Seek(long ms, bool recordHistory = true)
    {
        resumePosition=false;
        offeredPosition=0;
        var target = Math.Clamp(ms, 0, Math.Max(0, Duration - 1));
        if (recordHistory && loaded && Duration > 0 && (peer == null || (ready && BothReady && CanControl)))
        {
            var current = Math.Max(0, player.Time);
            if (Math.Abs(target - current) >= 500)
                seekHistory.Push(current);
        }
        if (peer != null) Intent("seek", ms);
        else if (player.IsSeekable) { ShowAction("seek", position:Math.Clamp(ms,0,Math.Max(0,player.Length-1))); SeekLocal(ms); NotifyDiscordPresence(); }
    }

    private void SeekLocal(long ms)
    {
        if (player.IsSeekable) player.Time = Math.Clamp(ms, 0, Math.Max(0, player.Length - 1));
    }

    private void Tracks(MenuItem menu, LibVLCSharp.Shared.Structures.TrackDescription[]? entries, int current)
    {
        if (MainMenu.IsOpen) return;
        var choices = (entries ?? []).Select(t => new Track(t.Id,TrackLabel(t.Id,t.Name))).ToArray();
        menu.IsEnabled = choices.Length != 0;
        if (!menu.Items.OfType<MenuItem>().Select(item => item.Tag).SequenceEqual(choices))
        {
            menu.Items.Clear();
            foreach (var choice in choices)
            {
                var item = new MenuItem { Header = choice.Id < 0 ? T("app.off") : choice.Label, Tag = choice,
                    ToggleType = MenuItemToggleType.Radio, GroupName = menu.Name };
                item.Click += (_, _) =>
                {
                    if (menu == AudioTracks) SelectAudioTrack(choice.Id);
                    else SelectSubtitleTrack(choice.Id);
                };
                menu.Items.Add(item);
            }
            if (trackMenus.TryGetValue(menu, out var native))
            {
                native.Items.Clear();
                CopyMenu(menu, native);
            }
        }
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
            item.IsChecked = item.Tag is Track t && t.Id == current;
    }

    private static string Clock(long ms, bool hours) =>
        TimeSpan.FromMilliseconds(Math.Max(0,ms)).ToString(hours ? @"hh\:mm\:ss" : @"mm\:ss");

    private void Refresh()
    {
        if (pendingSettingsSave && TimelineSync.Now >= settingsSaveDue) FlushSettingsSave();
        if(!operations.Busy && reloadAt!=0 && TimelineSync.Now>=reloadAt) _=ReloadStyle();
        if(operations.Busy) return;
        TickChatOverlay();
        TickReadyCheck();
        TickIntermission();
        RefreshStudio();
        if (transfer.State is "moving" or "paused") UpdateEarlyNotice();
        if(noticeUntil!=0 && TimelineSync.Now>=noticeUntil) {noticeUntil=0;Banner("");}
        if (!loaded) return;
        if (audioSync.ShouldApplyOnTick(player.IsPlaying, player.Volume, player.Mute, out var applyVol, out var applyMute))
        {
            player.Mute = applyMute;
            player.Volume = applyVol;
        }
        SelectLanguages();
        NextTick();
        updating = true;
        try
        {
            if (wasPlaying && player.State == VLCState.Ended)
            {
                SavePlayback();
                if (peer == null) ShowAction("end");
                NotifyDiscordPresence();
            }
            wasPlaying=player.IsPlaying;
            if (player.State == VLCState.Error) Banner(T("errors.playbackFailed"));
            if (ticks++ % 5 == 0)
            {
                Tracks(AudioTracks, player.AudioTrackDescription, player.AudioTrack);
                Tracks(SubTracks, player.SpuDescription, player.Spu);
            }
        }
        finally { updating = false; }
    }
}
