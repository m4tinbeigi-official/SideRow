using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LibVLCSharp.Shared;
using System.Text.Json;
using static SideRow.Desktop.TimelineSync;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private long? heard,seen,loopA,loopB;
    private long loopGate;
    private readonly SeekHistory seekHistory = new(10);
    private ChapterInfo[] parsedChapters = [];
    private ChapterInfo? introChapter;
    private string? memoryFile;
    private string HistoryRoot => testStorage ?? Path.GetDirectoryName(PreferencesFile)!;
    private string HistoryPath(string source) => PlaybackHistory.HistoryFilePath(HistoryRoot, source);

    private (long Position,bool Watched,long Updated) ProgressOf(string path)
    {
        var details=ProgressDetailsOf(path);
        return (details.Position,details.Watched,details.Updated);
    }

    private (long Position,long Duration,bool Watched,long Updated) ProgressDetailsOf(string path)
    {
        if(!useHistory) return default;
        var p=PlaybackHistory.ReadProgress(HistoryRoot,path);
        return (prefs.Remember?p.Position:0,p.Duration,p.Watched,p.Updated);
    }
    private PlaybackMemory? pending;
    private bool resumePosition;
    private bool skipNextResume;
    private long resumeAttempt;
    private long lastResumeSeek;
    private long saveAt;
    private bool useHistory=true;
    private string? testStorage=null;
    /// <summary>Test builds never read or write what the person keeps in SideRow.</summary>
    private string OwnFolder(string real) => testStorage ?? (useHistory ? real : Path.Combine(Path.GetTempPath(), "SideRow-test"));

    private void ResetPrecision(string source,bool early)
    {
        heard=seen=loopA=loopB=null;
        playOnLoad=false;
        fps=0;
        rateDue=0;
        videoDetails="";
        Bar.Timeline.Chapters=Hud.Timeline.Chapters=MiniTimeline.Chapters=[];
        parsedChapters=[];
        introChapter=null;
        SkipIntroButton.IsVisible=false;
        ChaptersMenu.Items.Clear();
        ChaptersMenu.IsEnabled=false;
        if (trackMenus.TryGetValue(ChaptersMenu, out var macChapters))
            macChapters.Items.Clear();
        pending=null;
        watched=false;
        resumeAttempt=0;
        lastResumeSeek=0;
        OfferSavedPosition(null);
        memoryFile=null;
        saveAt=Now+15000;
        if(early || !useHistory) return;
        try
        {
            var priorProgress=PlaybackHistory.ReadProgress(HistoryRoot,source);
            watched=priorProgress.Watched;
            if(!prefs.Remember)
            {
                skipNextResume=false;
                resumePosition=false;
                return;
            }
            memoryFile=HistoryPath(source);
            var existing=PlaybackHistory.ReadMemory(HistoryRoot,source);
            if(skipNextResume)
            {
                skipNextResume=false;
                resumePosition=false;
                if(existing!=null) pending=existing with { Position=0 };
                return;
            }
            if(existing!=null)
            {
                pending=PlaybackHistory.IsNearEnd(existing.Position,existing.Duration)
                    ? existing with { Position=0 }
                    : existing;
                watched|=existing.Watched;
            }
            resumePosition=pending!=null && pending.Position>0 && peer==null;
            OfferSavedPosition(pending);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) { pending=null; }
    }

    private void ClearResumeProgress(string path)
    {
        if(!useHistory) return;
        PlaybackHistory.ClearResumePosition(HistoryRoot,path);
        RefreshLibrary();
    }

    private void SetWatchedStatus(IEnumerable<string> paths,bool isWatched)
    {
        var targets=paths.Where(p=>!string.IsNullOrWhiteSpace(p))
            .Distinct(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal)
            .ToArray();
        if(targets.Length==0) return;
        if(useHistory) PlaybackHistory.SetWatchedBatch(HistoryRoot,targets,isWatched);
        if(loaded && !string.IsNullOrEmpty(movie))
        {
            var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
            var fullMovie=Path.GetFullPath(movie);
            if(targets.Any(p=>comparer.Equals(Path.GetFullPath(p),fullMovie)))
                watched=isWatched;
        }
        drawerHistoryAt=0;
        if(drawerOpen) RefreshDrawer();
        if(SeriesDetailView.IsVisible && activeSeriesCardId!=null)
            RefreshActiveSeriesDetailInPlace();
        if(useHistory) RefreshLibrary();
    }

    private void SavePlayback()
    {
        if(!loaded || string.IsNullOrEmpty(movie) || !useHistory || !prefs.Remember || memoryFile==null || pending!=null || offeredPosition>0 || Duration<=0 || player.State==VLCState.Error) return;
        var time=player.Time;
        var completedNow=PlaybackHistory.ShouldAutoMarkWatched(time,Duration,player.State==VLCState.Ended);
        var wasWatched=watched;
        watched|=completedNow;
        var savedPos=PlaybackHistory.ComputeSavedPosition(time,Duration,completedNow);
        var data=new PlaybackMemory(savedPos,player.AudioTrack,player.Spu,player.AudioDelay,player.SpuDelay,watched,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Duration);
        try
        {
            PlaybackHistory.SavePlayback(HistoryRoot,movie,data);
            if(!wasWatched && watched) drawerHistoryAt=0;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { memoryFile=null; Notice(T("errors.saveHistoryFailed")); }
    }

    private bool watched;
    private void RememberTick()
    {
        RoomResumeTick();
        if(pending is {} saved && Duration>0 &&
            (player.State==VLCState.Paused || player.IsPlaying && (!resumePosition || peer!=null)))
        {
            if(resumeAttempt==0)
            {
                if(player.AudioTrack!=saved.Audio && player.AudioTrackDescription?.Any(t=>t.Id==saved.Audio)==true)
                    player.SetAudioTrack(saved.Audio);
                if(player.Spu!=saved.Subtitle && player.SpuDescription?.Any(t=>t.Id==saved.Subtitle)==true)
                    player.SetSpu(saved.Subtitle);
                resumeAttempt=Now;
            }
            if(resumePosition && peer==null && saved.Position>0 && saved.Position<Duration && player.State==VLCState.Paused)
            {
                // A seek during initial stream selection may be discarded by VLC.
                // Confirm the paused clock before restoring stream preferences.
                if(Math.Abs(player.Time-saved.Position)>1000)
                {
                    if(Now-resumeAttempt<3000)
                    {
                        if(lastResumeSeek==0 || Now-lastResumeSeek>=600)
                        {
                            SeekLocal(saved.Position);
                            lastResumeSeek=Now;
                        }
                        return;
                    }
                    Notice(T("errors.noSavedPosition"));
                }
                else Notice(T("player.resumedAt",("time",Clock(player.Time,true))));
            }
            resumePosition=false;
            player.SetAudioDelay(saved.AudioUs);
            player.SetSpuDelay(saved.SubtitleUs);
            pending=null;
        }
        if(pending==null && !watched && Duration>0 && PlaybackHistory.ShouldAutoMarkWatched(player.Time,Duration,player.State==VLCState.Ended))
        {
            SavePlayback();
            saveAt=Now+15000;
        }
        if(Now>=saveAt) { SavePlayback();saveAt=Now+15000; }
        if (loopA is long a && loopB is long b && player.IsPlaying && player.Time>=b && Now>=loopGate)
        {
            loopGate=Now+Math.Max(600,clock.Ping*2+300);
            Seek(a, recordHistory: false);
        }
    }

    private bool StudioShortcut(KeyEventArgs e)
    {
        bool Handle(Action action) {e.Handled=true;action();return true;}
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.OemComma) return Handle(()=>_ = Settings());
        if(e.Key==Key.Escape && EpisodeDrawer.IsVisible) return Handle(HideDrawer);
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key is Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus)
            return Handle(()=>AdjustScale(e.Key is Key.Add or Key.OemPlus ? 5:-5));
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.K) return Handle(()=>_ = Palette());
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.F && browser.IsVisible) return Handle(browser.FocusSearch);
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.F && !loaded && !browser.IsVisible && LibraryView.IsVisible) return Handle(FocusLibrarySearch);
        if(browser.IsVisible) return false;
        if(e.Key==Key.Escape && miniPlayer) return Handle(ExitMiniPlayer);
        if(e.KeyModifiers==(DesktopKeys.Primary|KeyModifiers.Shift) && e.Key==Key.O) return Handle(()=>_ = PickFolder());
        if(e.Key==Key.Escape && Inspector.IsVisible) return Handle(ToggleInspector);
        if(e.Key==Key.Escape && !loaded && !browser.IsVisible && SeriesDetailView.IsVisible) return Handle(()=>CloseSeriesDetail());
        if(e.KeyModifiers==KeyModifiers.None && e.Key==Key.T) return Handle(Pin);
        if(!loaded) return false;
        if(e.KeyModifiers==DesktopKeys.Primary && e.Key==Key.Z) return Handle(UndoSeek);
        if(e.Key is Key.Left or Key.Right && (e.KeyModifiers == KeyModifiers.Shift || e.KeyModifiers == DesktopKeys.Primary))
            return Handle(()=>Seek(player.Time+(e.Key==Key.Left?-1:1)*(e.KeyModifiers==KeyModifiers.Shift?3000:60000)));
        if(e.KeyModifiers==KeyModifiers.Shift)
        {
            if(e.Key is Key.H or Key.J or Key.K) return Handle(()=>Align(e.Key));
            if(e.Key==Key.I) return Handle(ToggleTelemetryHud);
            if(e.Key==Key.S) return Handle(Snapshot);
            if(e.Key==Key.T) return Handle(ToggleMiniPlayer);
            if(IsSeries && e.Key==Key.E) return Handle(ToggleDrawer);
            if(IsSeries && e.Key is Key.N or Key.P) return Handle(()=>NavigateEpisode(e.Key==Key.N?1:-1));
        }
        if(e.KeyModifiers!=KeyModifiers.None) return false;
        return e.Key switch
        {
            Key.I or Key.Tab=>Handle(ToggleStats),
            Key.A=>Handle(()=>CycleAspect(false)),
            Key.C=>Handle(()=>CycleAspect(true)),
            Key.L=>Handle(Loop),
            Key.E=>Handle(Step),
            Key.OemOpenBrackets=>Handle(()=>JumpChapter(-1)),
            Key.OemCloseBrackets=>Handle(()=>JumpChapter(1)),
            _=>false
        };
    }

    private void UndoSeek()
    {
        if (!loaded || Duration <= 0) return;
        if (peer != null && (!ready || !BothReady || !CanControl))
        {
            Notice(T("room.hostOnlyNotice"));
            return;
        }
        if (!seekHistory.TryPop(out var pos))
        {
            Notice(T("player.nothingToUndo"));
            return;
        }
        Seek(pos, recordHistory: false);
        Notice(T("player.returnedTo", ("time", Clock(pos, Duration >= 3600000))));
    }

    private void JumpChapter(int delta)
    {
        if (!loaded || parsedChapters.Length == 0) return;
        var current = Math.Max(0, player.Time);
        var target = delta < 0
            ? ChapterNavigation.FindPrevious(parsedChapters, current)
            : ChapterNavigation.FindNext(parsedChapters, current);
        if (target is { } chapter)
        {
            Seek(chapter.StartMs);
            Notice(chapter.Name);
        }
        else
        {
            Notice(delta < 0 ? T("player.alreadyFirstChapter") : T("player.noNextChapter"));
        }
    }

    private void Align(Key key)
    {
        if(key==Key.H) {heard=player.Time;Notice(DesktopKeys.Label(T("player.soundMarked")));return;}
        if(key==Key.J) {seen=player.Time;Notice(DesktopKeys.Label(T("player.subtitleMarked")));return;}
        if(heard==null || seen==null) { Notice(DesktopKeys.Label(T("player.alignHintFirst")));return; }
        var ms=Math.Clamp(player.SpuDelay/1000+heard.Value-seen.Value,-600000,600000);
        Notice(player.SetSpuDelay(ms*1000)?T("player.subtitleDelayValue",("ms",$"{ms:+0;-0;0}")):T("errors.delayUnavailable"));
        heard=seen=null;
    }

    private void Step()
    {
        if(!loaded || holding || holdRequested) return;
        if(peer==null) {player.SetPause(true);player.NextFrame();NotifyDiscordPresence();}
        else
        {
            if(!ready) return;
            if(fps<=0) ReadMedia();
            if(fps<=0) {Notice(T("errors.noFrameRate"));return;}
            Intent("step",Math.Max(0,player.Time)+(long)Math.Round(1000/fps));
        }
        Notice(T("player.frameStep"));
    }

    private void ToggleStats()
    {
        if (loaded) StatsBox.IsVisible=!StatsBox.IsVisible;
    }

    private void Loop()
    {
        if(loopA==null) {loopA=Math.Max(0,player.Time);Notice(T("player.loopA",("time",Clock(loopA.Value,true))));}
        else if(loopB==null && player.Time>loopA+250) {loopB=player.Time;Notice(T("player.loopActive"));}
        else {loopA=loopB=null;Notice(T("player.loopCleared"));}
    }

    private void Pin()
    {
        Topmost=!Topmost;
        TopMenu.Header=Topmost?T("menu.disableAlwaysOnTop"):T("menu.alwaysOnTop");
        Notice(Topmost?T("menu.alwaysOnTop"):T("player.windowUnpinned"));
    }

    private void Snapshot()
    {
        if(!loaded || player.VoutCount==0) {Notice(T("errors.playFrameFirst"));return;}
        try
        {
            var dir=Path.Combine(testStorage??Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"SideRow");
            Directory.CreateDirectory(dir);
            var file=Path.Combine(dir,$"Frame-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            Notice(player.TakeSnapshot(0,file,0,0)?T("player.snapshotSaved"):T("errors.snapshotUnavailable"));
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {Notice(T("errors.snapshotPicturesFailed"));}
    }

    private async Task Palette()
    {
        var L = Localization.Loc.Instance;
        var commands=new List<(string Name,string Key,Action Run)> {
            (L["commands.openFile"],"Ctrl+O",()=>_ = Pick(false)),
            (L["commands.openFolder"],"Ctrl+Shift+O",()=>_ = PickFolder()),
            (L["commands.openUrl"],"Ctrl+U",()=>_ = PromptOpenUrlAsync()),
            (L["commands.preferences"],"Ctrl+,",()=>_ = Settings()),
            (L["commands.trackMuxEditor"],"Ctrl+M",()=>_ = OpenTools(false)),
            (L["commands.roomAndTransfer"],"",()=>ShowInspector(0)),
            (L["commands.syncAndFilters"],"",()=>ShowInspector(1)),
            (L["commands.mediaInfo"],"",()=>ShowInspector(2)),
            (L["commands.toggleInspector"],"",ToggleInspector),
            (L["commands.alwaysOnTop"],"T",Pin),
            (L["commands.toggleDialogueBoost"],"",ToggleDialogueBoost),
            (L["commands.nightMode"],"",ToggleNight),
            (L["commands.subtitleAppearance"],"",()=>StyleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)))};
        if(browser.IsVisible) commands.Add((L["commands.searchLibrary"],"Ctrl+F",browser.FocusSearch));
        else if(!loaded && LibraryView.IsVisible) commands.Add((L["commands.searchLibrary"],"Ctrl+F",FocusLibrarySearch));
        if(loaded) commands.AddRange([
            (L["commands.playPause"],"Space",Toggle),
            (L["commands.toggleFullscreen"],"F",Fullscreen),
            (L["commands.minimalInterface"],"Ctrl+H",Minimal),
            (L["commands.toggleMiniPlayer"],"Shift+T",ToggleMiniPlayer),
            (L["commands.undoLastSeek"],"Ctrl+Z",UndoSeek),
            (L["commands.prevChapter"],"[",()=>JumpChapter(-1)),
            (L["commands.nextChapter"],"]",()=>JumpChapter(1)),
            (L["commands.frameStep"],"E",Step),
            (L["commands.abLoop"],"L",Loop),
            (L["commands.saveSnapshot"],"Shift+S",Snapshot),
            (L["commands.statsForNerds"],"I / Tab",ToggleStats),
            (L["commands.toggleTelemetry"],"Shift+I",ToggleTelemetryHud),
            (L["commands.cycleAspect"],"A",()=>CycleAspect(false)),
            (L["commands.cycleCrop"],"C",()=>CycleAspect(true)),
            (L["commands.autoCrop"],"",()=>_ = RunAutoCropAsync(manual:true)),
            (L["commands.addSubtitle"],"Ctrl+L",()=>_ = Pick(true)),
            (L["commands.loadSecondarySubtitle"],"",()=>_ = PickSecondarySubtitleAsync()),
            (L["commands.searchSubtitles"],"",()=>_ = OpenSubtitleSearchAsync()),
            (L["commands.translateSubtitle"],"",()=>_ = OpenSubtitleTranslateAsync(null)),
            (L["commands.makeLighterCopy"],"",()=>_ = OpenProxyTranscoderAsync()),
            (L["commands.markSound"],"Shift+H",()=>Align(Key.H)),
            (L["commands.markSubtitle"],"Shift+J",()=>Align(Key.J)),
            (L["commands.alignSubtitle"],"Shift+K",()=>Align(Key.K)),
            (L["commands.resetSubTiming"],"",()=>Delay(true,0)),
            (L["commands.resetAudioTiming"],"",()=>Delay(false,0)),
            (L["commands.muteUnmute"],"M",ToggleMute),
            (L["commands.resetSpeed"],"",()=>SelectRate(1))]);
        if(IsSeries) commands.AddRange([
            (L["commands.nextEpisode"],"Shift+N",()=>NavigateEpisode(1)),
            (L["commands.prevEpisode"],"Shift+P",()=>NavigateEpisode(-1)),
            (L["commands.episodeDrawer"],"Shift+E",ToggleDrawer)]);
        if(loaded) commands.Add((L["commands.returnToLibrary"],"",ReturnToLibrary));
        commands.Add((L["commands.toggleChatOverlay"],"",ToggleRoomChatOverlay));
        if(host && epoch != "" && guests.Count > 0)
            commands.Add((readyCheck.Active ? L["commands.cancelReadyCheck"] : L["commands.readyCheck"],"",()=> { if(readyCheck.Active) CancelReadyCheck(true); else StartReadyCheck(); }));
        if(host && epoch != "")
            commands.Add((intermission.Active ? L["commands.cancelIntermission"] : L["commands.startIntermission"],"",()=> { if(intermission.Active) CancelIntermission(true, resumeNow: true); else StartIntermission(); }));
        if(CanShareSubtitle)
        {
            commands.Add((L["commands.shareSubtitle"],"",()=>_ = ShareSubtitleAsync(pickFile: false)));
            commands.Add((L["commands.shareSubtitleFile"],"",()=>_ = ShareSubtitleAsync(pickFile: true)));
        }
        if(ready) commands.Add((L["commands.syncNow"],"",()=>Intent("sync")));
        var choice=await new CommandPalette(commands.Select(c=>(c.Name,c.Key)).ToArray()).ShowDialog<string?>(this);
        if(!closed && choice!=null) commands.First(c=>c.Name==choice).Run();
    }
}
