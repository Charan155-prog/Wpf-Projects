using Microsoft.Win32;
using SterilizationGenie.Infrastructure;
using SterilizationGenie.Models;
using SterilizationGenie.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Collections.Concurrent;
using System.Threading;
using System.Text.Json;
using LiveCharts;
using LiveCharts.Wpf;

namespace SterilizationGenie.ViewModels;

public abstract partial class SterilizationDashboardViewModel : ObservableObject
{
    private readonly CycleDataService _dataService;
    private readonly AnomalyInferenceService _anomalyInferenceService;
    private readonly string _exportDirectory;
    private readonly string _appRoot;
    private readonly string _settingsPath;
    private readonly string _predictionCachePath;
    private readonly DispatcherTimer _liveTimer;
    private readonly SemaphoreSlim _onlineDeltaGate = new(1, 1);
    private readonly SemaphoreSlim _onlineQueueSignal = new(0);
    private readonly ConcurrentQueue<List<SterilizationCycle>> _onlineCycleQueue = new();
    private readonly SemaphoreSlim _onlineInferenceSignal = new(0);
    private readonly ConcurrentQueue<List<SterilizationCycle>> _onlineInferenceQueue = new();
    private readonly SemaphoreSlim _onlinePersistenceSignal = new(0);
    private readonly ConcurrentQueue<List<SterilizationCycle>> _onlinePersistenceQueue = new();
    private readonly SemaphoreSlim _onlineReadSignal = new(0);
    private bool _hasInitialized;

    // -- Online file-mode watching -----------------------------------------
    // The user selects a single .xlsx file from ConfigurationPopup.
    // FileSystemWatcher wakes a single long-lived delta reader. A periodic
    // fallback wake handles writers/filesystems that coalesce notifications.
    private FileSystemWatcher? _onlineFileWatcher;
    private CancellationTokenSource? _onlineProcessorCts;
    private Task? _onlineProcessorTask;
    private Task? _onlineInferenceProcessorTask;
    private Task? _onlinePersistenceProcessorTask;
    private Task? _onlineReadPumpTask;
    private string? _activeWorkbookPath;           // currently watched file
    private Dictionary<string, int> _onlineSheetRowPositions = new(StringComparer.OrdinalIgnoreCase);
    private bool _onlineVisualRefreshPending;

    // Sliding window for the live chart  -  oldest rows drop off so the chart
    // scrolls like a stock ticker instead of compressing.
    //
    // IMPORTANT: this must be sized to the LARGEST available time-range pill
    // (e.g. 24h), not the one currently selected. Rows are physically dropped
    // from _onlineCycles the moment the buffer exceeds this size, and once
    // dropped they can never come back. Sizing to only the *current* selection
    // (e.g. 5m) meant that as soon as the user later picked a longer range
    // (e.g. 30m), the extra history needed to fill it had already been evicted
    // while 5m was selected  -  the x-axis start would jump forward instead of
    // reaching back to the real session start, and any anomaly highlight in
    // that evicted span would disappear even though it was still "in range"
    // for the newly selected window.
    // Assumption: live data arrives at ~1 row/second at peak; we keep
    // (max_duration_seconds * 1.25) rows as a buffer so the filter always
    // has raw material to work with, for whichever range the user picks.
    // Floor of 120 rows (~2 min) for very short intervals; hard ceiling of
    // 10 000 rows to avoid unbounded memory growth.
    private int LiveChartWindow
    {
        get
        {
            if (TimeRangeOptions.Count == 0) return 120;
            var maxDuration = TimeRangeOptions.Max(o => o.Duration);
            var needed = (int)Math.Ceiling(maxDuration.TotalSeconds * 1.25);
            return Math.Max(120, Math.Min(needed, 10_000));
        }
    }

    // -- backing fields ----------------------------------------------------
    private bool _showRepresentations;
    private bool _isConfigurationPopupOpen;
    private bool _isDashboardSelected = true;
    private bool _isAlertsSelected;
    private bool _isSummarySelected;
    private bool _isOnline;
    private bool _isAuthenticated;
    private bool _parseExistingData = true;
    private bool _watchNewRowsData;
    private bool _isMetricSelectorOpen;
    private bool _isBusy;
    private bool _isExportPanelOpen;
    private bool _isDateCalendarOpen;
    private DateTime? _selectedChartDate = DateTime.Today;
    private string _loginUsername = string.Empty;
    private string _loginPassword = string.Empty;
    private string _loginErrorMessage = string.Empty;
    private string _lastActionMessage = "Ready.";
    private string _databaseConnectionStatus = "Database disconnected.";
    private string _databaseConnectionColor = "#E06262";
    private string _mlDetectionStatus = "Waiting for inference";
    private string _mlDetectionStatusColor = "#777777";
    private string _selectedRole = string.Empty;
    private bool _updatingAlertSensorFilters;
    private MetricOption? _selectedMetric;
    private ChartRepresentationOption? _selectedRepresentation;
    private string? _recipeHeaderKey;
    private string? _stepHeaderKey;
    private string? _stepNameHeaderKey;
    private bool _isSplitPanelView;
    private string? _onlineFocusedPanelFamily;
    private bool _isAlertsPanelCollapsed;
    private DateTime _timelineAxisOrigin = DateTime.MinValue;
    private DateTime? _offlineSyncWindowStart;
    private DateTime? _offlineSyncWindowEnd;
    private TimeSpan? _offlineSyncDuration;

    // Every distinct Step Name value ever seen, across ANY file/session (offline
    // imports, online connects, live appends)  -  never cleared except by Wipe
    // Database. OnlineStepNameOptions is rebuilt from this set rather than from
    // whatever happens to be in the *current* file, so e.g. importing a full
    // historical workbook offline first means going online afterward against a
    // sparse/just-starting live file still offers every step name up front  - 
    // the live chart itself naturally stays empty for a selected step until a
    // matching row actually streams in (PassesStepNameFilter already does that).
    private readonly HashSet<string> _knownStepNames = new(StringComparer.OrdinalIgnoreCase);
    private string? _alarmHeaderKey;
    private string? _durationHeaderKey;
    private CycleAttemptSelectOption? _selectedFailedCycle;
    private CycleAttemptSelectOption? _selectedGoodCycle;

    // -- unified cycle multi-select ----------------------------------------
    private readonly HashSet<string> _selectedCycleKeys = new(StringComparer.OrdinalIgnoreCase);

    // One-shot flag set by ResetConfiguration so SeedOnlineDashboardAsync knows
    // it must do a full re-seed instead of just resuming the existing window.
    private bool _onlineResetRequested;
    private bool _keepOfflineEmptyAfterReset;
    private bool _isOnlineConnectPending;
    private readonly Dictionary<LineSeries, double> _normalLegendStrokeThickness = new();

    // Captured the instant the user switches Online -> Offline. Holds the latest
    // RecordedAt timestamp that was visible in the online sliding window  -  i.e.
    // the "now" online was anchored to. While set, ApplyTimeRange uses this same
    // anchor for offline filtering so the offline view shows the identical
    // date/time window the user was just looking at in online mode, instead of
    // recomputing an independent "first row of the day" window from the full
    // offline dataset. Cleared whenever the user manually changes the date or a
    // fresh dataset is loaded, so normal offline browsing is unaffected.
    private DateTime? _offlineSyncAnchor;

    // Set alongside _offlineSyncAnchor when the in-memory online window was empty
    // at the moment of an online->offline switch. Tells ReloadOfflineCyclesAsync to
    // derive the sync anchor from the reloaded SQLite data's latest timestamp
    // instead of leaving the anchor unset.
    private bool _useDbLatestAsSyncAnchorFallback;

    // -- Separate cycle stores for each mode ------------------------------
    // Offline mode owns _offlineCycles (imported workbook, never touched by online logic).
    // Online mode owns _onlineCycles (only live/delta rows; starts empty on every new watch session).
    // VisibleCycles is a computed accessor so all analysis code remains unchanged.
    private List<SterilizationCycle> _offlineCycles = new();
    private List<SterilizationCycle> _onlineCycles = new();
    private List<AnomalyPredictionRow> _offlineMlPredictionRows = new();
    private List<AnomalyPredictionRow> _onlineMlPredictionRows = new();

    protected List<SterilizationCycle> VisibleCycles
    {
        get => _isOnline ? _onlineCycles : _offlineCycles;
        private set
        {
            if (_isOnline)
                _onlineCycles = value;
            else
                _offlineCycles = value;
        }
    }

    protected IReadOnlyList<AttemptSummary> AllAttemptSummaries { get; private set; } = Array.Empty<AttemptSummary>();
    protected Dictionary<int, string> RowIdToAttemptName { get; } = new();
    protected string AnalysisDataSignature { get; private set; } = string.Empty;

    protected SterilizationDashboardViewModel()
    {
        _appRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SterilizationGenie");
        var databasePath = Path.Combine(_appRoot, "sterilization-genie.db");
        _exportDirectory = Path.Combine(_appRoot, "Exports");
        _settingsPath = Path.Combine(_appRoot, "user-settings.json");
        _predictionCachePath = Path.Combine(_appRoot, "ml-predictions-cache.json");
        _dataService = new CycleDataService(databasePath);
        _anomalyInferenceService = new AnomalyInferenceService();
        // Load 03_inference_V.1.1.0.py and all phase models once in the
        // background. Online row scoring then reuses the warm process instead
        // of paying the model-load cost for every FileSystemWatcher event.
        _ = _anomalyInferenceService.WarmUpAsync();
        LoadUserSettings();
        LoadPredictionCache();

        BuildTimeRanges();
        BuildChartRepresentations();
        BuildAlertSensorFilterOptions();

        // Match the uploaded online view: the watcher imports rows, while this
        // one-second timer only redraws when the visible data signature changed.
        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveTimer.Tick += (_, _) =>
        {
            if (IsOnline && WatchNewRowsData && !string.IsNullOrWhiteSpace(_activeWorkbookPath))
                ScheduleOnlineDeltaRead(_activeWorkbookPath);
        };

        // -- Nav commands --
        ShowDashboardCommand = new RelayCommand(() =>
        {
            IsDashboardSelected = true; IsAlertsSelected = false;
            IsSummarySelected = false; IsConfigurationPopupOpen = false;
        });
        ShowAlertsCommand = new RelayCommand(() =>
        {
            IsDashboardSelected = false; IsAlertsSelected = true;
            IsSummarySelected = false; IsConfigurationPopupOpen = false;
        });
        ShowSummaryCommand = new RelayCommand(() =>
        {
            IsDashboardSelected = false; IsAlertsSelected = false;
            IsSummarySelected = true; IsConfigurationPopupOpen = false;
        });
        ShowSettingsCommand = new RelayCommand(() =>
        {
            if (!IsOnline) IsConfigurationPopupOpen = true;
        });
        CloseConfigurationPopupCommand = new RelayCommand(CloseConfigurationPopup);

        // -- Data commands --
        ImportWorkbookCommand = new RelayCommand(ImportWorkbook, () => !IsBusy);
        WipeDatabaseCommand = new RelayCommand(WipeDatabase, () => !IsBusy);
        ResetConfigurationCommand = new RelayCommand(ResetConfiguration);
        ExportCsvCommand = new RelayCommand(ExportCsv);
        ExportJsonCommand = new RelayCommand(ExportJson);

        // -- Online file picker (ConfigurationPopup "Select Live Excel File") --
        SelectOnlineFileCommand = new RelayCommand(SelectOnlineFile, () => !IsOnline && !IsBusy);

        // -- Chart commands --
        SelectTimeRangeCommand = new RelayCommand<TimeRangeOption>(SelectTimeRange);
        ToggleMetricSelectorCommand = new RelayCommand(() => IsMetricSelectorOpen = !IsMetricSelectorOpen);
        ToggleSplitPanelCommand = new RelayCommand(ToggleSplitPanel);
        ToggleAlertsPanelCommand = new RelayCommand(() => IsAlertsPanelCollapsed = !IsAlertsPanelCollapsed);
        ToggleExportPanelCommand = new RelayCommand(() => IsExportPanelOpen = !IsExportPanelOpen);
        CloseExportPanelCommand = new RelayCommand(() => IsExportPanelOpen = false);

        // -- Auth --
        LoginCommand = new RelayCommand(Login);
        LogoutCommand = new RelayCommand(Logout);
        ToggleAuthenticationCommand = new RelayCommand(ToggleAuthentication);
        ToggleOnlineCommand = new RelayCommand(ToggleOnline);

        Roles.Add("Admin"); Roles.Add("Manager");
        Roles.Add("Operator"); Roles.Add("Viewer");
        SelectedRole = "Admin";

        XAxisFormatter = _ => string.Empty;
        YAxisFormatter = v => v.ToString("0.00");
        // NOTE: BuildTimelineTooltipLabel (in the Support partial) appends the
        // matching ML anomaly reason(s) under the timestamp/value line whenever
        // the hovered point falls inside a scored anomaly row. Previously this
        // was a plain "HH:mm:ss  value" lambda that never called it, so hovering
        // an anomaly point never showed why it was flagged.
        TooltipLabelPoint = BuildTimelineTooltipLabel;

        InitDrillDown();
        _ = InitializeAsync();
    }

    // -- Collections ------------------------------------------------------
    public ObservableCollection<CycleHeaderDefinition> HeaderCatalog { get; } = new();
    public ObservableCollection<MetricOption> MetricOptions { get; } = new();
    public ObservableCollection<MetricSelectionOption> ComparisonMetricOptions { get; } = new();
    public ObservableCollection<SensorMetricGroup> SensorMetricGroups { get; } = new();
    public ObservableCollection<ChartRepresentationOption> ChartRepresentations { get; } = new();
    public ObservableCollection<TimeRangeOption> TimeRangeOptions { get; } = new();
    public ObservableCollection<MetricPoint> TrendSeries1 { get; } = new();
    public ObservableCollection<MetricPoint> TrendSeries2 { get; } = new();
    public ObservableCollection<MetricPoint> TrendSeries3 { get; } = new();
    public ObservableCollection<MetricPoint> TrendSeries4 { get; } = new();
    public ObservableCollection<TopMetricBar> BvMetricBars { get; } = new();
    public ObservableCollection<TopMetricBar> LpcMetricBars { get; } = new();
    public ObservableCollection<TopMetricBar> TopDefectBars { get; } = new();
    public ObservableCollection<TopMetricBar> AttemptStatusBars { get; } = new();
    public ObservableCollection<DashboardStatCard> DashboardStatCards { get; } = new();
    public ObservableCollection<EvAlertRow> AlertTiles { get; } = new();
    public ObservableCollection<AlertSensorFilterOption> AlertSensorFilterOptions { get; } = new();
    public ObservableCollection<CycleRunCard> CycleRuns { get; } = new();
    public ObservableCollection<CycleAttemptRow> CycleAttempts { get; } = new();
    public ObservableCollection<string> Roles { get; } = new();
    public ObservableCollection<CycleAttemptSelectOption> FailedCycleOptions { get; } = new();
    public ObservableCollection<CycleAttemptSelectOption> GoodCycleOptions { get; } = new();
    public ObservableCollection<CycleAttemptSelectOption> AllCycleOptions { get; } = new();
    public ObservableCollection<ChartLegendItem> ChartLegendItems { get; } = new();

    /// <summary>
    /// Step-name filter options shown in the online mode header.
    /// Populated from the live workbook's distinct STR34_Step_Name values when online monitoring starts.
    /// Multi-select: checked items restrict which incoming rows are shown on the live chart.
    /// An empty selection (or "All Steps" checked) means show everything.
    /// </summary>
    public ObservableCollection<OnlineStepNameOption> OnlineStepNameOptions { get; } = new();

    public SeriesCollection MainChartSeries { get; } = new SeriesCollection();
    public SeriesCollection OfflineMainChartSeries { get; } = new SeriesCollection();
    public SeriesCollection OnlineMainChartSeries { get; } = new SeriesCollection();

    // MainChartSeries is a mode-agnostic mirror of whichever chart is currently
    // active (see ApplyChartState), kept purely so drill-down point lookups can
    // read series values without caring whether Online or Offline is showing.
    // It is never assigned to any CartesianChart.Series in XAML - only
    // OfflineMainChartSeries and OnlineMainChartSeries are. LiveCharts'
    // SeriesCollection.Clear() unconditionally tries to erase every item it held
    // from "its" chart's view, which throws a NullReferenceException the first
    // time this runs in a session where MainChartSeries was populated (e.g. by
    // the initial cached-DB load on startup) but a chart was never actually
    // wired up to attach it (e.g. Online mode hasn't started yet). Nothing is
    // ever rendered from this collection, so it's safe to just swallow that.
    private void SafeClearMainChartSeries()
    {
        try
        {
            MainChartSeries.Clear();
        }
        catch (NullReferenceException)
        {
        }
    }

    public SeriesCollection TemperatureSplitSeries { get; private set; } = new SeriesCollection();
    public SeriesCollection PressureSplitSeries { get; private set; } = new SeriesCollection();
    public SeriesCollection LevelSplitSeries { get; private set; } = new SeriesCollection();
    public SeriesCollection ConductivitySplitSeries { get; private set; } = new SeriesCollection();
    public SeriesCollection F0SplitSeries { get; private set; } = new SeriesCollection();
    public SectionsCollection OfflineXAxisSections { get; private set; } = new SectionsCollection();
    public SectionsCollection OnlineXAxisSections { get; private set; } = new SectionsCollection();
    public SeriesCollection ActiveMainChartSeries => IsOnline ? OnlineMainChartSeries : OfflineMainChartSeries;
    public GridLength OfflineAlertsColumnWidth => IsAlertsPanelCollapsed
        ? new GridLength(54)
        : new GridLength(285);
    public GridLength OnlineAlertsColumnWidth => IsAlertsPanelCollapsed
        ? new GridLength(54)
        : new GridLength(320);
    public string AlertsPanelToggleGlyph => IsAlertsPanelCollapsed ? "\uE76B" : "\uE76C";
    public string[]? XLabels { get; protected set; } = Array.Empty<string>();
    public Func<double, string>? XAxisFormatter { get; protected set; } = _ => string.Empty;
    public Func<double, string>? YAxisFormatter { get; protected set; } = value => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    public Func<ChartPoint, string>? TooltipLabelPoint { get; protected set; }

    // -- Commands ---------------------------------------------------------
    public ICommand ShowDashboardCommand { get; }
    public ICommand ShowAlertsCommand { get; }
    public ICommand ShowSummaryCommand { get; }
    public ICommand ShowSettingsCommand { get; }
    public ICommand CloseConfigurationPopupCommand { get; }
    public ICommand ImportWorkbookCommand { get; }
    public ICommand WipeDatabaseCommand { get; }
    public ICommand ResetConfigurationCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand ExportJsonCommand { get; }
    public ICommand SelectTimeRangeCommand { get; }
    public ICommand LoginCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand ToggleAuthenticationCommand { get; }
    public ICommand ToggleOnlineCommand { get; }
    public ICommand ToggleMetricSelectorCommand { get; }
    public ICommand ToggleSplitPanelCommand { get; }
    public ICommand ToggleAlertsPanelCommand { get; }
    public ICommand ToggleExportPanelCommand { get; }
    public ICommand CloseExportPanelCommand { get; }

    // NEW: file picker for online mode.
    // Bound in ConfigurationPopup.xaml as SelectOnlineFileCommand.
    public ICommand SelectOnlineFileCommand { get; }

    // -- Online watch-file properties --------------------------------------
    /// <summary>Full path of the Excel file selected for online monitoring.</summary>
    public string OnlineWatchFilePath
    {
        get => _activeWorkbookPath ?? string.Empty;
        private set
        {
            if (!string.Equals(_activeWorkbookPath, value, StringComparison.Ordinal))
            {
                _activeWorkbookPath = string.IsNullOrWhiteSpace(value) ? null : value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OnlineWatchFileName));
                OnPropertyChanged(nameof(HasOnlineWatchFile));
                SaveUserSettings();
            }
        }
    }

    public string OnlineWatchFileName => string.IsNullOrWhiteSpace(_activeWorkbookPath)
        ? "No file selected"
        : Path.GetFileName(_activeWorkbookPath);

    /// <summary>True once the user has selected a live Excel file.</summary>
    public bool HasOnlineWatchFile => !string.IsNullOrWhiteSpace(_activeWorkbookPath)
                                      && File.Exists(_activeWorkbookPath);

    /// <summary>
    /// Summary label shown on the online step-name ComboBox overlay.
    /// "All Steps" when nothing is filtered; otherwise lists the selected names.
    /// </summary>
    public string OnlineStepNamesSummary
    {
        get
        {
            if (OnlineStepNameOptions.FirstOrDefault(o => o.IsAll)?.IsChecked == true)
                return "All Steps";
            if (AreAllStepNamesSelected()) return "All Steps";

            var selected = OnlineStepNameOptions.Where(o => !o.IsAll && o.IsChecked).Select(o => o.DisplayName).ToList();
            if (selected.Count == 0) return "Select steps";
            return selected.Count == 1 ? selected[0] : $"{selected.Count} steps selected";
        }
    }

    // -- Export panel -----------------------------------------------------
    public bool IsExportPanelOpen
    {
        get => _isExportPanelOpen;
        set
        {
            if (SetProperty(ref _isExportPanelOpen, value))
                OnPropertyChanged(nameof(ExportPanelSummary));
        }
    }

    public string ExportPanelSummary
    {
        get
        {
            var lines = new List<string>
            {
                $"View         : {SelectedRepresentationDisplayName}",
                "Mode         : Line",
                $"Date         : {SelectedChartDateText}",
                $"Time window  : {CurrentRangeLabel}",
                $"Cycles shown : {SelectedCyclesSummary}",
                $"Metric       : {SelectedMetric?.DisplayName ?? "(none)"}",
                $"Series count : {MainChartSeries.Count}",
                $"Workbook     : {ImportedWorkbookName}"
            };
            return string.Join(Environment.NewLine, lines);
        }
    }

    // -- View/nav state ----------------------------------------------------
    public bool IsConfigurationPopupOpen
    {
        get => _isConfigurationPopupOpen;
        set => SetProperty(ref _isConfigurationPopupOpen, value);
    }
    public bool IsDashboardSelected
    {
        get => _isDashboardSelected;
        set { if (SetProperty(ref _isDashboardSelected, value)) NotifyViewVisibility(); }
    }
    public bool IsAlertsSelected
    {
        get => _isAlertsSelected;
        set { if (SetProperty(ref _isAlertsSelected, value)) NotifyViewVisibility(); }
    }
    public bool IsSummarySelected
    {
        get => _isSummarySelected;
        set { if (SetProperty(ref _isSummarySelected, value)) NotifyViewVisibility(); }
    }
    private void NotifyViewVisibility()
    {
        OnPropertyChanged(nameof(ShowDashboardView));
        OnPropertyChanged(nameof(ShowAlertsView));
        OnPropertyChanged(nameof(ShowSummaryView));
        OnPropertyChanged(nameof(ShowSettingsView));
    }
    public bool ShowDashboardView => IsDashboardSelected;
    public bool ShowAlertsView => IsAlertsSelected;
    public bool ShowSummaryView => IsSummarySelected;
    public bool ShowSettingsView => false;

    // -- IsOnline toggle ---------------------------------------------------
    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (SetProperty(ref _isOnline, value))
            {
                OnPropertyChanged(nameof(OnlineStatusLabel));
                OnPropertyChanged(nameof(OnlineStatusColor));
                if (SelectOnlineFileCommand is RelayCommand rc) rc.RaiseCanExecuteChanged();

                if (!value)
                {
                    IsSplitPanelView = false;
                    OnlineFocusedPanelFamily = null;
                    // Do NOT touch WatchNewRowsData here  -  preserve the user's checkbox
                    // state so it still shows their intent when they open ConfigPopup again.

                    // Keep the same time coordinates the user was viewing online, while
                    // letting offline reload its own persisted/imported dataset.
                    CaptureOnlineTimelineSyncWindow();
                    _showRepresentations = true;
                    _selectedRepresentation = ChartRepresentations.FirstOrDefault(
                        option => string.Equals(option.Key, "timeline", StringComparison.OrdinalIgnoreCase))
                        ?? ChartRepresentations.FirstOrDefault();
                    SelectAllSensorHeadersSilently();

                    // The offline chart reloads the same rows from SQLite, so carry
                    // their already-computed online predictions across as well. This
                    // keeps alert cards and red anomaly intervals visible at the same
                    // timestamp without rerunning or fabricating inference.
                    var offlinePredictions = _offlineMlPredictionRows
                        .ToDictionary(PredictionIdentity, row => row, StringComparer.OrdinalIgnoreCase);
                    foreach (var row in _onlineMlPredictionRows)
                        offlinePredictions[PredictionIdentity(row)] = row;
                    _offlineMlPredictionRows = offlinePredictions.Values
                        .OrderBy(row => row.Timestamp ?? row.InferredAt)
                        .ToList();

                    _useDbLatestAsSyncAnchorFallback = _offlineSyncAnchor is null;

                    if (_onlineCycles.Count > 0 && !_keepOfflineEmptyAfterReset)
                    {
                        _offlineCycles = _onlineCycles.ToList();
                        if (_offlineCycles.Count > 0)
                            _selectedChartDate = _offlineCycles.Max(cycle => cycle.RecordedAt).Date;
                        AnalysisDataSignature = string.Empty;
                        RefreshAllVisuals();
                    }

                    _liveTimer.Stop();
                    StopOnlineMonitoring();
                    IsDrillDownOpen = false;
                    // Reload the full dataset from DB so offline view shows everything
                    // accumulated so far, not just the sliding-window memory slice.
                    _ = ReloadOfflineCyclesAsync();
                    LastActionMessage = "Switched to offline mode - showing all stored data.";
                }
                else
                {
                    // Guard: require a valid file to be selected first.
                    if (!HasOnlineWatchFile)
                    {
                        LastActionMessage = "Select a live Excel file before going online.";
                        _isOnline = false;
                        OnPropertyChanged(nameof(IsOnline));
                        OnPropertyChanged(nameof(OnlineStatusLabel));
                        OnPropertyChanged(nameof(OnlineStatusColor));
                        IsConfigurationPopupOpen = true;
                        return;
                    }
                    IsConfigurationPopupOpen = false;
                    WatchNewRowsData = true;
                    IsDrillDownOpen = false;
                    _isOnlineConnectPending = true;
                    SelectAllSensorHeadersSilently();
                    OnPropertyChanged(nameof(SelectedMetricsSummary));
                    OnPropertyChanged(nameof(EmptyStateMessage));
                    // A new online session invalidates any previously captured
                    // online->offline sync anchor.
                    _offlineSyncAnchor = null;
                    _useDbLatestAsSyncAnchorFallback = false;
                    _liveTimer.Start();
                    _ = StartOnlineMonitoringAsync();
                    LastActionMessage = $"Online: watching {Path.GetFileName(OnlineWatchFilePath)} for new rows.";
                }
            }
        }
    }
    public string OnlineStatusLabel => _isOnline ? "Online" : "Offline";
    public string OnlineStatusColor => _isOnline ? "#48D964" : "#E06262";
    public bool IsSplitPanelView
    {
        get => _isSplitPanelView;
        private set
        {
            if (SetProperty(ref _isSplitPanelView, value))
            {
                if (value)
                    SyncSplitPanelSeries();
            }
        }
    }
    public string? OnlineFocusedPanelFamily
    {
        get => _onlineFocusedPanelFamily;
        private set
        {
            if (SetProperty(ref _onlineFocusedPanelFamily, value))
                OnPropertyChanged(nameof(OnlineFocusedPanelTitle));
        }
    }
    public string OnlineFocusedPanelTitle => GetPanelDisplayName(OnlineFocusedPanelFamily);
    public bool IsAlertsPanelCollapsed
    {
        get => _isAlertsPanelCollapsed;
        private set
        {
            if (SetProperty(ref _isAlertsPanelCollapsed, value))
            {
                OnPropertyChanged(nameof(OfflineAlertsColumnWidth));
                OnPropertyChanged(nameof(OnlineAlertsColumnWidth));
                OnPropertyChanged(nameof(AlertsPanelToggleGlyph));
            }
        }
    }
    public string MlDetectionStatus
    {
        get => _mlDetectionStatus;
        private set => SetProperty(ref _mlDetectionStatus, value);
    }
    public string MlDetectionStatusColor
    {
        get => _mlDetectionStatusColor;
        private set => SetProperty(ref _mlDetectionStatusColor, value);
    }

    // -- Misc bindable properties ------------------------------------------
    public string SelectedRole
    {
        get => _selectedRole;
        set { if (SetProperty(ref _selectedRole, value)) OnPropertyChanged(nameof(CurrentUserDisplayName)); }
    }
    public MetricOption? SelectedMetric
    {
        get => _selectedMetric;
        set { if (SetProperty(ref _selectedMetric, value)) RefreshAllVisuals(); }
    }
    public ChartRepresentationOption? SelectedRepresentation
    {
        get => _selectedRepresentation;
        set
        {
            if (SetProperty(ref _selectedRepresentation, value))
            {
                OnPropertyChanged(nameof(SelectedRepresentationDisplayName));
                OnPropertyChanged(nameof(ChartModeLabel));
                OnPropertyChanged(nameof(XAxisTitle));
                OnPropertyChanged(nameof(YAxisTitle));
                OnPropertyChanged(nameof(YAxisMin));
                OnPropertyChanged(nameof(YAxisMax));
                _showRepresentations = true;
                RefreshAllVisuals();
            }
        }
    }
    public bool ShowSensorSelector => string.Equals(
        SelectedRepresentation?.Key, "timeline", StringComparison.OrdinalIgnoreCase);
    public bool CanToggleChartMode => false;
    public bool HasRenderableSeries => (IsOnline ? OnlineMainChartSeries : OfflineMainChartSeries).Count > 0;
    public string SelectedRepresentationDisplayName =>
        SelectedRepresentation?.DisplayName ?? "Select comparison view";
    public string ChartModeLabel => "Line graph mode";

    public bool IsDateCalendarOpen
    {
        get => _isDateCalendarOpen;
        set => SetProperty(ref _isDateCalendarOpen, value);
    }
    public DateTime? SelectedChartDate
    {
        get => _selectedChartDate;
        set
        {
            var normalized = value?.Date;
            if (SetProperty(ref _selectedChartDate, normalized))
            {
                if (_isDateCalendarOpen)
                {
                    _isDateCalendarOpen = false;
                    OnPropertyChanged(nameof(IsDateCalendarOpen));
                }

                // If the user navigates to a different date than the one captured
                // when switching from online mode, the synced "now" anchor no
                // longer applies  -  drop it so ApplyTimeRange resumes its normal
                // first-row-of-day windowing for offline browsing.
                if (_offlineSyncAnchor.HasValue && normalized != _offlineSyncAnchor.Value.Date)
                    _offlineSyncAnchor = null;

                OnPropertyChanged(nameof(SelectedChartDateText));
                OnPropertyChanged(nameof(AvailableDateStart));
                OnPropertyChanged(nameof(AvailableDateEnd));
                _showRepresentations = true;
                RefreshAllVisuals();
            }
        }
    }
    public string SelectedChartDateText => SelectedChartDate?.ToString("dd-MM-yyyy") ?? "Select date";
    public IEnumerable<DateTime> AvailableDates =>
        VisibleCycles.Select(c => c.RecordedAt.Date).Distinct().OrderBy(d => d);
    public DateTime? AvailableDateStart =>
        VisibleCycles.Count == 0 ? null : VisibleCycles.Min(c => c.RecordedAt).Date;
    public DateTime? AvailableDateEnd =>
        VisibleCycles.Count == 0 ? null : VisibleCycles.Max(c => c.RecordedAt).Date;

    public string XAxisTitle => SelectedRepresentation?.Key switch
    {
        "good-failed-envelope" => $"Recorded time in {CurrentRangeLabel} window on {SelectedChartDateText}",
        "cycles-info" => $"Recorded time in {CurrentRangeLabel} window on {SelectedChartDateText}",
        "cycle-duration" => "Cycle attempts",
        "temperature-profile" => $"Recorded time in {CurrentRangeLabel} window on {SelectedChartDateText}",
        "pressure-profile" => $"Recorded time in {CurrentRangeLabel} window on {SelectedChartDateText}",
        "f0-exposure" => "Cycle attempts",
        "level-conductivity" => "Cycle attempts",
        "recipe-step-map" => "Cycle attempts",
        "timeline" => $"Recorded time on {SelectedChartDateText}",
        _ => $"Recorded time on {SelectedChartDateText}"
    };
    public string YAxisTitle => SelectedRepresentation?.Key switch
    {
        "good-failed-envelope" => "Temperature sensor value from workbook",
        "cycles-info" => "Cycle duration / process metric",
        "cycle-duration" => "Duration / process step",
        "temperature-profile" => "Average temperature across selected sensors",
        "pressure-profile" => "Average pressure across selected sensors",
        "f0-exposure" => "Peak F0 value",
        "level-conductivity" => "Average level / conductivity value",
        "recipe-step-map" => "Step / stage count",
        "timeline" => "Selected live sensor values",
        _ => "Sensor value"
    };
    public double YAxisMin { get => _yAxisMin; set => SetProperty(ref _yAxisMin, value); }
    public double YAxisMax { get => _yAxisMax; set => SetProperty(ref _yAxisMax, value); }
    public double XAxisSeparatorStep { get => _xAxisSeparatorStep; set => SetProperty(ref _xAxisSeparatorStep, value); }
    // XAxisMin/XAxisMax are set by ApplyChartState to give the x-axis a small
    // right-side padding (half a tick step) so the last label is never clipped.
    // Bind these to Axis.MinValue / Axis.MaxValue in the XAML CartesianChart.
    public double XAxisMin { get => _xAxisMin; set => SetProperty(ref _xAxisMin, value); }
    public double XAxisMax { get => _xAxisMax; set => SetProperty(ref _xAxisMax, value); }
    private double _yAxisMin = double.NaN;
    private double _yAxisMax = double.NaN;
    private double _xAxisSeparatorStep = 1d;
    private double _xAxisMin = double.NaN;
    private double _xAxisMax = double.NaN;

    public string EmptyStateMessage => SelectedRepresentation is null
        ? "Choose a comparison view to start."
        : IsOnline && HasOnlineWatchFile && (_isOnlineConnectPending || VisibleCycles.Count == 0)
            ? "Waiting for live new rows."
        : ShowSensorSelector && !GetActiveMetrics().Any()
            ? "Select one or more sensor values to render the chart."
            : "No data available for the current selection.";

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        set
        {
            if (SetProperty(ref _isAuthenticated, value))
            {
                OnPropertyChanged(nameof(ShowLoginOverlay));
                OnPropertyChanged(nameof(CurrentUserDisplayName));
                OnPropertyChanged(nameof(AuthenticationActionLabel));
                OnPropertyChanged(nameof(AuthenticationActionGlyph));
            }
        }
    }
    public bool ShowLoginOverlay => !IsAuthenticated;
    public string CurrentUserDisplayName => IsAuthenticated ? SelectedRole : "Guest";
    public string AuthenticationActionLabel => IsAuthenticated ? "Logout" : "Login";
    public string AuthenticationActionGlyph => IsAuthenticated ? "\uE8AC" : "\uE8D4";

    public string LoginUsername
    {
        get => _loginUsername; set => SetProperty(ref _loginUsername, value);
    }
    public string LoginPassword
    {
        get => _loginPassword; private set => SetProperty(ref _loginPassword, value);
    }
    public string LoginErrorMessage
    {
        get => _loginErrorMessage; set => SetProperty(ref _loginErrorMessage, value);
    }
    public void UpdateLoginPassword(string password) => LoginPassword = password;

    public bool ParseExistingData { get => _parseExistingData; set => SetProperty(ref _parseExistingData, value); }
    public bool WatchNewRowsData
    {
        get => _watchNewRowsData;
        set
        {
            if (SetProperty(ref _watchNewRowsData, value))
                SaveUserSettings();
        }
    }

    public string SelectedAlertSensorsSummary
    {
        get
        {
            var children = AlertSensorFilterOptions.Where(option => !option.IsAll).ToList();
            var selected = children.Where(option => option.IsChecked).ToList();
            if (selected.Count == children.Count) return "All Sensors";
            if (selected.Count == 0) return "Select Sensors";
            return string.Join(", ", selected.Select(option => option.DisplayName));
        }
    }

    private void BuildAlertSensorFilterOptions()
    {
        AlertSensorFilterOptions.Clear();
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("ALL", "All Sensors", true, this));
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("LEVEL", "Level", false, this));
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("TEMPERATURE", "Temperature", false, this));
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("PRESSURE", "Pressure", false, this));
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("CONDUCTIVITY", "Conductivity", false, this));
        AlertSensorFilterOptions.Add(new AlertSensorFilterOption("F0", "F0/Lethality", false, this));
    }

    private void OnAlertSensorFilterChanged(AlertSensorFilterOption changed)
    {
        if (_updatingAlertSensorFilters) return;
        _updatingAlertSensorFilters = true;
        try
        {
            var all = AlertSensorFilterOptions.First(option => option.IsAll);
            var children = AlertSensorFilterOptions.Where(option => !option.IsAll).ToList();
            if (changed.IsAll)
            {
                foreach (var child in children) child.SetCheckedSilently(changed.IsChecked);
                foreach (var child in children) child.RaiseIsChecked();
            }
            else
            {
                all.SetCheckedSilently(children.All(option => option.IsChecked));
                all.RaiseIsChecked();
            }
        }
        finally { _updatingAlertSensorFilters = false; }

        OnPropertyChanged(nameof(SelectedAlertSensorsSummary));
        RefreshAlertTiles();
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                if (ImportWorkbookCommand is RelayCommand ic) ic.RaiseCanExecuteChanged();
                if (WipeDatabaseCommand is RelayCommand wc) wc.RaiseCanExecuteChanged();
                if (SelectOnlineFileCommand is RelayCommand sc) sc.RaiseCanExecuteChanged();
            }
        }
    }

    public string LastActionMessage
    {
        get => _lastActionMessage; set => SetProperty(ref _lastActionMessage, value);
    }
    public string DatabaseConnectionStatus
    {
        get => _databaseConnectionStatus; private set => SetProperty(ref _databaseConnectionStatus, value);
    }
    public string DatabaseConnectionColor
    {
        get => _databaseConnectionColor; private set => SetProperty(ref _databaseConnectionColor, value);
    }

    public bool IsMetricSelectorOpen { get => _isMetricSelectorOpen; set => SetProperty(ref _isMetricSelectorOpen, value); }

    public string? RecipeHeaderKey { get => _recipeHeaderKey; private set => _recipeHeaderKey = value; }
    public string? StepHeaderKey { get => _stepHeaderKey; private set => _stepHeaderKey = value; }
    public string? StepNameHeaderKey { get => _stepNameHeaderKey; private set => _stepNameHeaderKey = value; }
    public string? AlarmHeaderKey { get => _alarmHeaderKey; private set => _alarmHeaderKey = value; }
    public string? DurationHeaderKey { get => _durationHeaderKey; private set => _durationHeaderKey = value; }

    public bool HasCycleData => VisibleCycles.Count > 0;

    public CycleAttemptSelectOption? SelectedFailedCycle
    {
        get => _selectedFailedCycle;
        set
        {
            if (SetProperty(ref _selectedFailedCycle, value))
            {
                OnPropertyChanged(nameof(SelectedFailedCycleLabel));
                OnPropertyChanged(nameof(CycleSelectionSummary));
                RefreshAllVisuals();
            }
        }
    }
    public CycleAttemptSelectOption? SelectedGoodCycle
    {
        get => _selectedGoodCycle;
        set
        {
            if (SetProperty(ref _selectedGoodCycle, value))
            {
                OnPropertyChanged(nameof(SelectedGoodCycleLabel));
                OnPropertyChanged(nameof(CycleSelectionSummary));
                RefreshAllVisuals();
            }
        }
    }

    public string SelectedFailedCycleLabel => _selectedFailedCycle?.DisplayName ?? "All failed";
    public string SelectedGoodCycleLabel => _selectedGoodCycle?.DisplayName ?? "All good";

    public string SelectedCyclesSummary
    {
        get
        {
            var count = _selectedCycleKeys.Count;
            if (count == 0) return "All Cycles";
            var allOption = AllCycleOptions.FirstOrDefault(o => o.IsAll);
            if (allOption is not null && _selectedCycleKeys.Contains(allOption.Key)) return "All Cycles";
            return count == 1
                ? AllCycleOptions.FirstOrDefault(o => _selectedCycleKeys.Contains(o.Key))?.DisplayName ?? "1 cycle selected"
                : $"{count} cycles selected";
        }
    }

    public bool IsCycleOptionSelected(string key) => _selectedCycleKeys.Contains(key);
    public bool IsAllCyclesSelected
    {
        get
        {
            var allKey = AllCycleOptions.FirstOrDefault(o => o.IsAll)?.Key;
            if (allKey is null)
                return false;

            if (_selectedCycleKeys.Contains(allKey))
                return true;

            var selectableKeys = AllCycleOptions
                .Where(o => !o.IsAll)
                .Select(o => o.Key)
                .ToList();
            return selectableKeys.Count > 0 &&
                   selectableKeys.All(key => _selectedCycleKeys.Contains(key));
        }
    }

    public void ToggleCycleSelection(CycleAttemptSelectOption option, bool isSelected)
    {
        if (option is null) return;
        if (option.IsAll)
        {
            _selectedCycleKeys.Clear();
            if (isSelected) _selectedCycleKeys.Add(option.Key);
            foreach (var o in AllCycleOptions) o.NotifyIsSelected();
        }
        else
        {
            var allKey = AllCycleOptions.FirstOrDefault(o => o.IsAll)?.Key;
            var wasAllSelected = allKey is not null && _selectedCycleKeys.Contains(allKey);
            if (wasAllSelected && !isSelected)
            {
                _selectedCycleKeys.Clear();
                foreach (var selectable in AllCycleOptions.Where(o => !o.IsAll && !string.Equals(o.Key, option.Key, StringComparison.OrdinalIgnoreCase)))
                    _selectedCycleKeys.Add(selectable.Key);
            }
            else if (wasAllSelected && isSelected)
            {
                return;
            }

            if (allKey is not null) _selectedCycleKeys.Remove(allKey);
            if (isSelected) _selectedCycleKeys.Add(option.Key);
            else _selectedCycleKeys.Remove(option.Key);

            var selectableKeys = AllCycleOptions
                .Where(o => !o.IsAll)
                .Select(o => o.Key)
                .ToList();
            if (allKey is not null &&
                selectableKeys.Count > 0 &&
                selectableKeys.All(key => _selectedCycleKeys.Contains(key)))
            {
                _selectedCycleKeys.Clear();
                _selectedCycleKeys.Add(allKey);
            }

            if (_selectedCycleKeys.Count == 0 && allKey is not null)
            {
                _selectedCycleKeys.Add(allKey);
                AllCycleOptions.FirstOrDefault(o => o.IsAll)?.NotifyIsSelected();
            }
        }
        foreach (var o in AllCycleOptions) o.NotifyIsSelected();
        SyncLegacyCycleSelectors();
        OnPropertyChanged(nameof(SelectedCyclesSummary));
        OnPropertyChanged(nameof(CycleSelectionSummary));

        // A cycle choice is an explicit offline request to open the timeline.
        // Fresh imports and configuration resets remain blank until this point.
        if (!IsOnline && !_showRepresentations)
        {
            _showRepresentations = true;
            _selectedRepresentation = ChartRepresentations.FirstOrDefault(r =>
                string.Equals(r.Key, "timeline", StringComparison.OrdinalIgnoreCase));
            SelectAllSensorHeadersSilently();
            OnPropertyChanged(nameof(SelectedRepresentation));
            OnPropertyChanged(nameof(SelectedRepresentationDisplayName));
            OnPropertyChanged(nameof(ShowSensorSelector));
            OnPropertyChanged(nameof(ChartModeLabel));
            OnPropertyChanged(nameof(EmptyStateMessage));
        }

        RefreshAllVisuals();
    }

    private void SyncLegacyCycleSelectors()
    {
        var allKey = AllCycleOptions.FirstOrDefault(o => o.IsAll)?.Key;
        var isAllSelected = allKey is not null && _selectedCycleKeys.Contains(allKey);

        if (isAllSelected || _selectedCycleKeys.Count == 0)
        {
            _selectedFailedCycle = FailedCycleOptions.FirstOrDefault(o => o.IsAll) ?? FailedCycleOptions.FirstOrDefault();
            _selectedGoodCycle = GoodCycleOptions.FirstOrDefault(o => o.IsAll) ?? GoodCycleOptions.FirstOrDefault();
        }
        else
        {
            var gk = GoodCycleOptions.FirstOrDefault(o => !o.IsAll && _selectedCycleKeys.Contains(o.Key))?.Key;
            var fk = FailedCycleOptions.FirstOrDefault(o => !o.IsAll && _selectedCycleKeys.Contains(o.Key))?.Key;
            _selectedFailedCycle = fk is null
                ? FailedCycleOptions.FirstOrDefault(o => o.IsAll) ?? FailedCycleOptions.FirstOrDefault()
                : FailedCycleOptions.FirstOrDefault(o => o.Key == fk);
            _selectedGoodCycle = gk is null
                ? GoodCycleOptions.FirstOrDefault(o => o.IsAll) ?? GoodCycleOptions.FirstOrDefault()
                : GoodCycleOptions.FirstOrDefault(o => o.Key == gk);
        }

        OnPropertyChanged(nameof(SelectedFailedCycle));
        OnPropertyChanged(nameof(SelectedGoodCycle));
        OnPropertyChanged(nameof(SelectedFailedCycleLabel));
        OnPropertyChanged(nameof(SelectedGoodCycleLabel));
    }

    public string CycleSelectionSummary
    {
        get
        {
            var failed = _selectedFailedCycle is null ? "all failed" : _selectedFailedCycle.DisplayName;
            var good = _selectedGoodCycle is null ? "all good" : _selectedGoodCycle.DisplayName;
            return $"Comparing {failed} vs {good}";
        }
    }

    private string _drillDownYAxisTitle = "Sensor Values";
    public string DrillDownYAxisTitle { get => _drillDownYAxisTitle; set => SetProperty(ref _drillDownYAxisTitle, value); }

    private string _drillDownXAxisTitle = "Elapsed Time (Minutes)";
    public string DrillDownXAxisTitle { get => _drillDownXAxisTitle; set => SetProperty(ref _drillDownXAxisTitle, value); }

    private string _drillDownPointSummary = "Click a point to inspect the workbook coordinates.";
    public string DrillDownPointSummary { get => _drillDownPointSummary; set => SetProperty(ref _drillDownPointSummary, value); }

    private void BuildChartRepresentations()
    {
        ChartRepresentations.Clear();
        ChartRepresentations.Add(new ChartRepresentationOption("timeline", "Live Sensor Timeline", true));
        ChartRepresentations.Add(new ChartRepresentationOption("good-failed-envelope", "Good vs Failed Min/Max", true));
        ChartRepresentations.Add(new ChartRepresentationOption("cycles-info", "Cycles Info", false));
        ChartRepresentations.Add(new ChartRepresentationOption("cycle-duration", "Cycle Duration Analytics", false));
        ChartRepresentations.Add(new ChartRepresentationOption("temperature-profile", "Temperature Sensor Profile", true));
        ChartRepresentations.Add(new ChartRepresentationOption("pressure-profile", "Pressure Sensor Profile", true));
        ChartRepresentations.Add(new ChartRepresentationOption("f0-exposure", "F0 Score & Exposure", true));
        ChartRepresentations.Add(new ChartRepresentationOption("level-conductivity", "Chamber Level & Conductivity", true));
        ChartRepresentations.Add(new ChartRepresentationOption("recipe-step-map", "Recipe Loading & Steps", false));
        _selectedRepresentation = ChartRepresentations.FirstOrDefault();
    }

    protected void RebuildAbsoluteAttemptMapping()
    {
        RowIdToAttemptName.Clear();
        if (VisibleCycles.Count == 0 || string.IsNullOrWhiteSpace(StepHeaderKey))
        {
            AllAttemptSummaries = Array.Empty<AttemptSummary>();
            return;
        }

        var attempts = new List<AttemptSummary>();
        var sheetOrdinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var sheetGroup in VisibleCycles.GroupBy(c => c.SheetName).OrderBy(g => g.Min(c => c.RecordedAt)))
        {
            var ordered = sheetGroup.OrderBy(c => c.RecordedAt).ToList();
            var sheetAttempts = BuildSheetAttempts(sheetGroup.Key, ordered, sheetOrdinals);
            attempts.AddRange(sheetAttempts);
            foreach (var a in sheetAttempts)
                foreach (var r in a.Rows) RowIdToAttemptName[r.Id] = a.Name;
        }
        AllAttemptSummaries = attempts;
    }

    // =====================================================================
    //  Initialise
    // =====================================================================
    private async Task InitializeAsync()
    {
        if (_hasInitialized) return;
        _hasInitialized = true;
        LastActionMessage = "Connecting to SQLite database...";
        DatabaseConnectionStatus = "Connecting...";
        DatabaseConnectionColor = "#D68A00";
        try
        {
            await Task.Run(() => _dataService.EnsureDatabaseAsync());
            var loaded = await TryLoadWorkbookBackedCyclesAsync();
            _offlineCycles = loaded;
            ResetHeaderKeys();
            // Seed step-name filter from startup data so the dropdown is ready
            // before the user imports anything new.
            if (loaded.Count > 0)
                SeedStepNameOptionsFromCycles(loaded);
            MergeCachedPredictionsForLoadedRows(loaded);
            // Do NOT call EnsureSelectedChartDate() here and do NOT set
            // _showRepresentations = true. That call jumps SelectedChartDate to the
            // latest date found in the imported/stored workbook (e.g. 19-12-2025)
            // and rendering a representation by default makes offline mode open a
            // report immediately. Offline mode must stay on today's date with the
            // 5m time range until the user explicitly picks a comparison view.
            if (loaded.Count > 0 && !_keepOfflineEmptyAfterReset)
                ApplyOfflineRestoredSessionDefaults();
            else
                ApplyOfflineFreshLoadDefaults();
            await Task.Yield();
            if (Application.Current?.Dispatcher is { } d)
                await d.InvokeAsync(RefreshAllVisuals, DispatcherPriority.Background);
            else
                RefreshAllVisuals();
            DatabaseConnectionStatus = $"SQLite connected. {VisibleCycles.Count} rows available.";
            DatabaseConnectionColor = "#3BCB78";
            LastActionMessage = VisibleCycles.Count == 0
                ? "Ready. Import a workbook to begin."
                : $"Loaded {VisibleCycles.Count} workbook-backed rows.";
        }
        catch (Exception ex)
        {
            DatabaseConnectionStatus = $"Connection failed: {ex.Message}";
            DatabaseConnectionColor = "#E74C3C";
            LastActionMessage = "Unable to initialise local database.";
        }
    }

    private async Task<List<SterilizationCycle>> TryLoadWorkbookBackedCyclesAsync()
    {
        // On startup we load whatever was previously persisted to the local SQLite DB.
        // We do NOT auto-import any workbook from disk  -  the user must explicitly use
        // Import Workbook (offline) or Select Live Excel (online) to load new data.
        // The old ResolvePreferredWorkbookPath logic was silently importing the live
        // Excel file on every app launch, which caused the Config popup to behave as
        // if a file had already been selected and triggered unexpected UI side-effects.
        var existingCycles = await Task.Run(() => _dataService.LoadExistingCyclesAsync());
        if (existingCycles.Count == 0)
        {
            LastActionMessage = "No stored data. Import a workbook to begin.";
            return [];
        }

        LastActionMessage = $"Loaded {existingCycles.Count} previously imported rows from local database.";
        return existingCycles;
    }

    // =====================================================================
    //  Import / Wipe / Reset
    // =====================================================================
    private async void ImportWorkbook()
    {
        if (IsBusy) return;
        var dlg = new OpenFileDialog
        {
            Filter = "Excel Files (*.xlsx)|*.xlsx|All files (*.*)|*.*",
            Multiselect = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        LastActionMessage = "Importing workbook(s)  -  dynamic header analysis...";
        DatabaseConnectionStatus = "Writing rows to SQLite...";
        DatabaseConnectionColor = "#D68A00";
        try
        {
            var importer = new WorkbookImportService();
            // Support multi-file selection via ImportFiles()
            var result = await Task.Run(() =>
                dlg.FileNames.Length == 1
                    ? importer.ImportFile(dlg.FileNames[0])
                    : importer.ImportFiles(dlg.FileNames));

            if (!result.Success)
            {
                LastActionMessage = $"Import failed: {result.Error}";
                DatabaseConnectionStatus = "Import failed before database update.";
                DatabaseConnectionColor = "#E74C3C";
                return;
            }

            await Task.Run(() => _dataService.ReplaceAllCyclesAsync(result.ImportedCycles));
            // NOTE: deliberately NOT touching _activeWorkbookPath / OnlineWatchFilePath /
            // _onlineSheetRowPositions here. Importing a file offline must be completely
            // independent of the "Select Live Excel" watch-file selection  -  only
            // SelectOnlineFile() (the "Select Live Excel" button) may set those. Previously
            // a single-file import here silently overwrote the live watch-file path, so the
            // just-imported file would incorrectly appear in the "Select Live Excel" box
            // even though the user never picked it as the live file.
            // Import always targets the offline store  -  the online store is unaffected.
            _offlineCycles = result.ImportedCycles;
            _keepOfflineEmptyAfterReset = false;
            SaveUserSettings();
            // RefreshMlInferenceAsync now merges new ML rows into
            // _offlineMlPredictionRows rather than overwriting it outright (so
            // multi-file imports can accumulate results across several calls,
            // one per file). That means a *fresh* import must explicitly clear
            // out whatever prediction rows are left over from whatever was
            // previously loaded  -  otherwise stale rows from a prior, now
            // ReplaceAllCyclesAsync-discarded dataset would still show up
            // mixed in with this import's results.
            _offlineMlPredictionRows = [];
            SavePredictionCache();
            // A freshly-imported workbook may have a completely different column
            // layout than whatever was previously loaded, so the old header keys
            // must not leak in. RebuildHeaderCatalog() is sticky (keeps a key if no
            // match is found) precisely so an online live window doesn't lose its
            // keys  -  that stickiness must not let a stale key from a prior dataset
            // survive into a deliberately fresh import.
            ResetHeaderKeys();
            RebuildHeaderCatalog();
            RebuildAbsoluteAttemptMapping();
            // Seed step-name filter from the freshly imported data so the dropdown
            // is populated in offline mode without needing to go online first.
            SeedStepNameOptionsFromCycles(result.ImportedCycles);
            // Do NOT set _showRepresentations = true and do NOT call
            // EnsureSelectedChartDate()  -  importing data should not auto-open a
            // report. Stay on today's date with the 5m time range until the user
            // explicitly makes a selection.
            ApplyOfflineFreshLoadDefaults();
            RefreshAllVisuals();
            DatabaseConnectionStatus = $"SQLite connected. {result.ImportedCycles.Count} rows - {result.ImportedHeaders.Count} headers.";
            DatabaseConnectionColor = "#3BCB78";
            LastActionMessage = $"Imported {result.ImportedCycles.Count} row(s) from {dlg.FileNames.Length} file(s).";
            // Release the busy flag now that the data import itself is done, so
            // Wipe DB / Import Excel Data become clickable again immediately  - 
            // previously this method awaited ML inference (which can take a while)
            // before IsBusy was cleared, leaving both buttons disabled/unresponsive
            // for the whole ML run after every import.
            IsBusy = false;

            // Run ML anomaly detection for every imported file, not just when
            // exactly one file was selected. Previously this whole block was
            // skipped for multi-file imports (`if (dlg.FileNames.Length == 1)`),
            // so offline detection silently never ran whenever more than one
            // workbook was chosen. The Python worker needs one concrete .xlsx
            // path per call, so for multi-file imports we run inference once
            // per source file and scope each call to that file's own rows
            // (matched by SourceWorkbookName, which WorkbookImportService sets
            // from Path.GetFileName), then merge all the resulting prediction
            // rows together.
            var importedFilePaths = dlg.FileNames.ToList();
            var offlineSnapshot = _offlineCycles;
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var filePath in importedFilePaths)
                    {
                        var fileName = Path.GetFileName(filePath);
                        var scopeRows = importedFilePaths.Count == 1
                            ? offlineSnapshot
                            : offlineSnapshot
                                .Where(cycle => string.Equals(cycle.SourceWorkbookName, fileName, StringComparison.OrdinalIgnoreCase))
                                .ToList();

                        if (scopeRows.Count == 0)
                            continue;

                        // â”€â”€ FIX (Issue 4): Check for a pre-existing live_predictions.json
                        // in the same folder as the imported workbook. If found, load its
                        // predictions directly so offline mode shows the same anomaly alerts
                        // that the ML inference already produced for this file.
                        var fileDir = Path.GetDirectoryName(filePath) ?? string.Empty;
                        var candidateJsons = new[]
                        {
                            Path.Combine(fileDir, "live_predictions.json"),
                            Path.Combine(fileDir, Path.GetFileNameWithoutExtension(filePath) + "_offline.json"),
                            Path.Combine(fileDir, Path.GetFileNameWithoutExtension(filePath) + "_live.json"),
                        };
                        var prebuiltJson = candidateJsons.FirstOrDefault(File.Exists);
                        if (prebuiltJson is not null)
                        {
                            var jsonResult = AnomalyInferenceService.LoadFromJsonFile(prebuiltJson);
                            if (jsonResult.Success && jsonResult.Rows.Count > 0)
                            {
                                await Application.Current.Dispatcher.InvokeAsync(() =>
                                {
                                    MergeOfflineMlResults(jsonResult, scopeRows);
                                    LastActionMessage = $"Loaded {jsonResult.Rows.Count(r => r.Anomaly)} anomaly prediction(s) from {Path.GetFileName(prebuiltJson)}.";
                                });
                                continue; // skip Python inference â€” JSON already has results
                            }
                        }


                        // IMPORTANT: Dispatcher.InvokeAsync takes an Action  -  passing an
                        // `async () => await ...` lambda made it async-void under the
                        // hood, so the await here returned as soon as the lambda started
                        // rather than when RefreshMlInferenceAsync actually finished.
                        // .Task.Unwrap() makes this genuinely wait for ML scoring (and
                        // therefore properly serializes multiple files through the
                        // single-process _workerGate one at a time instead of racing).
                        await Application.Current.Dispatcher
                            .InvokeAsync(() => RefreshMlInferenceAsync(filePath, isOnlineMode: false, scopeRows))
                            .Task.Unwrap();
                    }
                }
                catch (Exception ex)
                {
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                        LastActionMessage = $"ML anomaly detection failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            LastActionMessage = $"Unexpected error: {ex.Message}";
            DatabaseConnectionStatus = $"Database update failed: {ex.Message}";
            DatabaseConnectionColor = "#E74C3C";
        }
        finally { IsBusy = false; }
    }

    private async void WipeDatabase()
    {
        if (IsBusy) return;
        IsBusy = true;
        LastActionMessage = "Wiping database...";
        DatabaseConnectionStatus = "Clearing SQLite rows...";
        DatabaseConnectionColor = "#D68A00";
        try
        {
            if (IsOnline)
            {
                _liveTimer.Stop();
                StopOnlineMonitoring();
            }

            await Task.Run(() => _dataService.ReplaceAllCyclesAsync([]));
            _offlineCycles = [];
            _onlineCycles = [];
            _offlineMlPredictionRows = [];
            _onlineMlPredictionRows = [];
            _offlineSyncAnchor = null;
            _useDbLatestAsSyncAnchorFallback = false;
            ResetHeaderKeys();
            // NOTE: deliberately NOT clearing _knownStepNames here. Wipe DB clears stored
            // row/cycle data, but the step-name vocabulary the dropdown is built from is
            // metadata, not data  -  clearing it would mean every "Wipe DB then connect a
            // sparse/just-starting live file" cycle throws away every step name the user
            // has ever seen, leaving the dropdown empty again until the new file happens
            // to produce each step name itself. Keeping it means the dropdown stays fully
            // populated across wipes, which is the actual point of this registry.
            OfflineMainChartSeries.Clear();
            OnlineMainChartSeries.Clear();
            SafeClearMainChartSeries();
            AlertTiles.Clear();
            AllAttemptSummaries = Array.Empty<AttemptSummary>();
            RowIdToAttemptName.Clear();
            SelectedChartDate = DateTime.Today;
            RefreshAllVisuals();
            DatabaseConnectionStatus = "SQLite connected. 0 rows available.";
            DatabaseConnectionColor = "#3BCB78";
            LastActionMessage = "Database wiped. Header catalogue cleared.";
        }
        catch (Exception ex)
        {
            LastActionMessage = $"Unexpected error: {ex.Message}";
            DatabaseConnectionStatus = $"Wipe failed: {ex.Message}";
            DatabaseConnectionColor = "#E74C3C";
        }
        finally { IsBusy = false; }
    }

    private void ResetConfiguration()
    {
        // Reset Configuration has no effect while in Online mode  -  the user must
        // switch to Offline mode, reset there, then switch back to Online for the
        // Live Data view to restart.
        if (IsOnline)
        {
            return;
        }

        ParseExistingData = true;
        WatchNewRowsData = false;
        IsMetricSelectorOpen = false;
        IsDrillDownOpen = false;
        _showRepresentations = false;

        foreach (var o in ComparisonMetricOptions) o.SetSelectedSilently(false);
        _selectedMetric = null;
        _selectedRepresentation = null;

        _selectedCycleKeys.Clear();
        _selectedCycleKeys.Add("__ALL__");
        foreach (var o in AllCycleOptions) o.NotifyIsSelected();
        OnPropertyChanged(nameof(SelectedCyclesSummary));

        foreach (var r in TimeRangeOptions)
            r.IsSelected = string.Equals(r.Label, "5m", StringComparison.OrdinalIgnoreCase);

        _selectedChartDate = DateTime.Today;
        _offlineSyncAnchor = null;
        _useDbLatestAsSyncAnchorFallback = false;
        _keepOfflineEmptyAfterReset = true;
        SaveUserSettings();
        OfflineMainChartSeries.Clear();
        SafeClearMainChartSeries();
        ChartLegendItems.Clear();
        AlertTiles.Clear();

        // Mark that the next time the user switches to Online mode, the Live Data
        // view should restart from scratch (full re-seed) instead of resuming the
        // accumulated live window. This is consumed by SeedOnlineDashboardAsync,
        // which  -  because _onlineResetRequested is true  -  calls
        // PrepareOnlineChartDefaults(preserveTimeRange: true) so the 5m
        // selection set above survives the re-seed instead of being overwritten
        // back to the online-connect default of 30m.
        _onlineResetRequested = true;

        foreach (var p in new[]
        {
            nameof(SelectedChartDate), nameof(SelectedChartDateText),
            nameof(AvailableDateStart), nameof(AvailableDateEnd),
            nameof(SelectedRepresentation), nameof(SelectedRepresentationDisplayName),
            nameof(SelectedMetric), nameof(SelectedMetricsSummary),
            nameof(ShowSensorSelector), nameof(ChartModeLabel), nameof(EmptyStateMessage),
            nameof(CurrentRangeLabel)
        }) OnPropertyChanged(p);
        RefreshAllVisuals();
    }

    // =====================================================================
    //  Auth
    // =====================================================================
    private void Login()
    {
        if (LoginUsername == "admin" && LoginPassword == "admin")
        {
            IsAuthenticated = true;
            LoginErrorMessage = string.Empty;
            _ = InitializeAsync();
        }
        else { LoginErrorMessage = "Invalid username or password."; }
    }
    private void Logout()
    {
        IsAuthenticated = false;
        LoginUsername = string.Empty;
        LoginPassword = string.Empty;
        LoginErrorMessage = string.Empty;
    }

    private void ToggleAuthentication()
    {
        if (IsAuthenticated)
        {
            var result = MessageBox.Show(
                "Are you sure you want to log out?",
                "Confirm Logout",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            if (result == MessageBoxResult.Yes)
                Logout();
        }
        else
            LoginErrorMessage = string.Empty;
    }

    // =====================================================================
    //  Online toggle
    // =====================================================================
    private void ToggleOnline() => IsOnline = !IsOnline;

    private void ToggleSplitPanel()
    {
        if (!IsOnline)
        {
            OnlineFocusedPanelFamily = null;
            IsSplitPanelView = false;
            return;
        }

        OnlineFocusedPanelFamily = null;
        RefreshAllVisuals();
        IsSplitPanelView = !IsSplitPanelView;
    }

    public void OpenOnlinePanelFullView(string? panelFamily)
    {
        if (!IsOnline || string.IsNullOrWhiteSpace(panelFamily))
            return;

        OnlineFocusedPanelFamily = panelFamily.Trim();
        IsSplitPanelView = false;
        RefreshAllVisuals();
        LastActionMessage = $"Online: showing {OnlineFocusedPanelFamily} full live view.";
    }

    private void CloseConfigurationPopup()
    {
        IsConfigurationPopupOpen = false;
        IsMetricSelectorOpen = false;

        // Only auto-start online mode when the user explicitly checked "Watch for New Rows"
        // AND there is a valid file selected AND we are not already online.
        // Do NOT auto-go-online merely because the popup was opened and closed  -  the user
        // may have just been checking settings while staying in offline mode.
        if (!IsOnline && HasOnlineWatchFile && WatchNewRowsData)
        {
            IsOnline = true;
        }
    }

    // ---------------------------------------------------------------------
    //  File picker for online mode
    //  Opens a standard OpenFileDialog limited to .xlsx files.
    //  The selected path is stored in _activeWorkbookPath / OnlineWatchFilePath.
    // ---------------------------------------------------------------------
    private void SelectOnlineFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the Excel file to watch for live row additions",
            Filter = "Excel workbooks (*.xlsx)|*.xlsx|All files (*.*)|*.*",
            InitialDirectory = !string.IsNullOrWhiteSpace(_activeWorkbookPath) && File.Exists(_activeWorkbookPath)
                ? Path.GetDirectoryName(_activeWorkbookPath)
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog() != true) return;

        OnlineWatchFilePath = dlg.FileName;

        // Snapshot current row counts immediately when the live file is selected.
        // Rows generated after this point should be treated as live deltas even if
        // Online mode is opened a little later.
        try
        {
            var importer = new WorkbookImportService();
            var snapshot = importer.ImportFile(dlg.FileName);
            _onlineSheetRowPositions = snapshot.Success
                ? new Dictionary<string, int>(snapshot.ImportedSheetRowPositions, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _onlineSheetRowPositions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
        LastActionMessage = $"Live file set: {Path.GetFileName(dlg.FileName)}";

        // If already online, restart the watcher against the new file.
        if (IsOnline)
        {
            StopOnlineMonitoring();
            _ = StartOnlineMonitoringAsync();
        }
    }

    // =====================================================================
    //  Online monitoring  -  FileSystemWatcher on the selected single file
    // =====================================================================

    /// <summary>
    /// Attaches a FileSystemWatcher to the directory of the selected file,
    /// filtered to that filename only.  On each Change event the delta reader
    /// is debounced 500 ms then called.
    /// </summary>
    private async Task StartOnlineMonitoringAsync()
    {
        var path = _activeWorkbookPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            LastActionMessage = "Online mode needs a valid Excel file to watch.";
            return;
        }

        StopOnlineMonitoring();

        var importer = new WorkbookImportService();
        var snapshot = await Task.Run(() => importer.ImportFile(path));
        if (!snapshot.Success)
        {
            LastActionMessage = $"Live workbook is temporarily unreadable; watching for the next save. {snapshot.Error}";
            snapshot = new WorkbookImportResult
            {
                Success = true,
                SourceFiles = new List<string> { Path.GetFileName(path) }
            };
        }

        if (_onlineSheetRowPositions.Count == 0)
        {
            _onlineSheetRowPositions = new Dictionary<string, int>(
                snapshot.ImportedSheetRowPositions, StringComparer.OrdinalIgnoreCase);
        }

        await SeedOnlineDashboardAsync(path, snapshot);

        try
        {
            LastActionMessage = "Preparing live ML inference...";
            var inferenceStepNames = await _anomalyInferenceService.PrimeOnlineAsync(path);
            MergeKnownStepNames(inferenceStepNames);
        }
        catch (Exception ex)
        {
            LastActionMessage = $"Live ML inference warm-up failed; live scoring will retry on new rows. {ex.Message}";
        }

        _onlineProcessorCts = new CancellationTokenSource();
        _onlineProcessorTask = Task.Run(() =>
            ProcessOnlineCycleQueueAsyncFast(_onlineProcessorCts.Token));
        _onlineInferenceProcessorTask = Task.Run(() =>
            ProcessOnlineInferenceQueueAsync(_onlineProcessorCts.Token));
        _onlinePersistenceProcessorTask = Task.Run(() =>
            ProcessOnlinePersistenceQueueAsync(_onlineProcessorCts.Token));
        _onlineReadPumpTask = Task.Run(() =>
            ProcessOnlineReadPumpAsync(_onlineProcessorCts.Token));

        var dir = Path.GetDirectoryName(path)!;
        var file = Path.GetFileName(path);

        _onlineFileWatcher = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };
        _onlineFileWatcher.Changed += OnOnlineFileChanged;
        _onlineFileWatcher.Created += OnOnlineFileChanged;
        _onlineFileWatcher.Renamed += OnOnlineFileRenamed;

        ScheduleOnlineDeltaRead(path);
        LastActionMessage = $"Watching {file} for new rows...";
    }

    private async Task SeedOnlineDashboardAsync(string path, WorkbookImportResult snapshot)
    {
        var workbookName = Path.GetFileName(path);
        // Only replace the in-memory view when:
        //   (a) The user explicitly triggered ResetConfiguration (_onlineResetRequested), OR
        //   (b) We have no accumulated online data yet, OR
        //   (c) The file is a completely different workbook than what we were watching.
        // Do NOT replace when ParseExistingData is true  -  that flag is for the offline
        // import workflow and must not cause the live chart to restart from zero every
        // time the user briefly peeks at the offline view then toggles back Online.
        var isResetReseed = _onlineResetRequested;
        var shouldReplaceView =
            _onlineResetRequested ||
            _onlineCycles.Count == 0 ||
            !_onlineCycles.Any(cycle => string.Equals(cycle.SourceWorkbookName, workbookName, StringComparison.OrdinalIgnoreCase));

        _onlineResetRequested = false;   // consume the one-shot flag

        if (!shouldReplaceView)
        {
            // Catch up any rows that arrived in the live Excel file while the user was
            // in offline mode. The snapshot was just read from disk and reflects the
            // current file state; _onlineCycles holds only what was merged before the
            // offline switch. Any row in the snapshot with a RecordedAt timestamp newer
            // than the last in-memory online row was written during the offline period
            // and must be merged now  -  otherwise those rows are silently skipped because
            // _onlineSheetRowPositions was already advanced past them when we read the
            // snapshot above, so the FileSystemWatcher delta reader will never see them.
            var lastOnlineTime = _onlineCycles.Count > 0
                ? _onlineCycles.Max(c => c.RecordedAt)
                : DateTime.MinValue;

            var existingKeys = _onlineCycles
                .Select(CycleIdentity)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var catchUpRows = snapshot.ImportedCycles
                .Where(c => c.RecordedAt >= lastOnlineTime)
                .Where(c => !existingKeys.Contains(CycleIdentity(c)))
                .ToList();

            if (catchUpRows.Count > 0)
            {
                // Persist the catch-up rows so SQLite stays consistent with the
                // in-memory window (same as the live delta consumer does for new rows).
                await _dataService.SaveCyclesAsync(catchUpRows);
                MergeOnlineCycles(catchUpRows);
                QueueOnlineInferenceRows(catchUpRows);
                LastActionMessage = $"Resumed online  -  caught up {catchUpRows.Count} row(s) written while offline.";
            }
            else
            {
                LastActionMessage = $"Resumed online monitoring  -  {_onlineCycles.Count} rows retained.";
            }

            var rowsNeedingInference = snapshot.ImportedCycles
                .Where(row => !HasOnlinePredictionForCycle(row))
                .OrderBy(row => row.RecordedAt)
                .ToList();
            QueueOnlineInferenceRows(rowsNeedingInference);

            // Continue from where we left off  -  re-apply chart defaults and redraw
            // without replacing _onlineCycles (the accumulated live window is preserved).
            SeedOnlineStepNameOptions(snapshot.ImportedCycles);
            EnsureStepSelectionMatchesRows(snapshot.ImportedCycles.Concat(_onlineCycles).ToList());
            PrepareOnlineChartDefaults(preserveTimeRange: isResetReseed);
            EnsureSelectedChartDate();
            RefreshAllVisuals();
            CompleteOnlineConnectPending();
            return;
        }

        // Online monitoring starts with an empty live window. Existing workbook
        // rows establish the delta cursor and selector metadata only; the chart
        // begins when rows are appended after monitoring starts.
        _onlineCycles = new List<SterilizationCycle>();
        _onlineMlPredictionRows = new List<AnomalyPredictionRow>();
        ResetHeaderKeys();

        SeedOnlineStepNameOptions(snapshot.ImportedCycles);
        EnsureStepSelectionMatchesRows(snapshot.ImportedCycles);
        PrepareOnlineChartDefaults(preserveTimeRange: isResetReseed);
        EnsureSelectedChartDate();
        RefreshAllVisuals();
        CompleteOnlineConnectPending();
        DatabaseConnectionStatus = $"SQLite connected. Watching for new rows (snapshot: {snapshot.ImportedCycles.Count} existing).";
        DatabaseConnectionColor = "#3BCB78";
    }

    private void QueueOnlineInferenceRows(IReadOnlyList<SterilizationCycle> rows)
    {
        if (rows.Count == 0)
            return;

        _onlineInferenceQueue.Enqueue(rows.ToList());
        _onlineInferenceSignal.Release();
    }

    private bool HasOnlinePredictionForCycle(SterilizationCycle row)
    {
        var rowSecond = row.RecordedAt.AddTicks(-(row.RecordedAt.Ticks % TimeSpan.TicksPerSecond));
        return _onlineMlPredictionRows.Any(prediction =>
            prediction.Timestamp.HasValue &&
            prediction.Timestamp.Value.AddTicks(-(prediction.Timestamp.Value.Ticks % TimeSpan.TicksPerSecond)) == rowSecond);
    }
    private void CompleteOnlineConnectPending()
    {
        if (!_isOnlineConnectPending)
            return;

        _isOnlineConnectPending = false;
        OnPropertyChanged(nameof(EmptyStateMessage));
    }

    /// <summary>
    /// Re-applies the standard online chart defaults (timeline view, line mode,
    /// "All Cycles" selection) after (re)connecting to a live workbook.
    /// </summary>
    /// <param name="preserveTimeRange">
    /// When true, leaves TimeRangeOptions exactly as they currently are instead of
    /// forcing the "30m" online-connect default. Used when this re-seed was
    /// triggered by ResetConfiguration, which already set the time range to "5m"
    ///  -  without this flag, that selection would be silently overwritten back to
    /// 30m by this async continuation, which is the root cause of "Reset Config"
    /// appearing not to take effect while online.
    /// </param>
    private void PrepareOnlineChartDefaults(bool preserveTimeRange = false)
    {
        _showRepresentations = true;
        _selectedRepresentation = ChartRepresentations.FirstOrDefault(
            option => string.Equals(option.Key, "timeline", StringComparison.OrdinalIgnoreCase))
            ?? ChartRepresentations.FirstOrDefault();

        if (!preserveTimeRange)
        {
            foreach (var option in TimeRangeOptions)
            {
                option.IsSelected = string.Equals(option.Label, "5m", StringComparison.OrdinalIgnoreCase);
            }
        }

        _selectedCycleKeys.Clear();
        _selectedCycleKeys.Add("__ALL__");
        SelectAllSensorHeadersSilently();

        OnPropertyChanged(nameof(SelectedRepresentation));
        OnPropertyChanged(nameof(SelectedRepresentationDisplayName));
        OnPropertyChanged(nameof(ChartModeLabel));
        OnPropertyChanged(nameof(ShowSensorSelector));
        OnPropertyChanged(nameof(CurrentRangeLabel));
        OnPropertyChanged(nameof(SelectedMetricsSummary));
        OnPropertyChanged(nameof(EmptyStateMessage));
    }

    /// <summary>
    /// Resolves a header's normalized key by scanning the given cycles' own value
    /// headers directly  -  independent of HeaderCatalog/RebuildHeaderCatalog, which may
    /// not have run yet (e.g. on the very first online connect). Mirrors the matching
    /// logic of FindHeaderKey (substring match against NormalizedName) but works off
    /// an arbitrary cycle list instead of the cached HeaderCatalog.
    /// </summary>
    private static string? FindHeaderKeyInCycles(IReadOnlyList<SterilizationCycle> cycles, params string[] candidates)
    {
        var normalizedNames = cycles
            .SelectMany(c => c.Values)
            .Where(v => v.Header is not null)
            .Select(v => v.Header!.NormalizedName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var candidate in candidates)
        {
            var match = normalizedNames.FirstOrDefault(
                n => n.Contains(candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return null;
    }

    /// <summary>
    /// Clears all dynamically-resolved header keys (Recipe/Step/StepName/Alarm/Duration).
    /// RebuildHeaderCatalog() is deliberately "sticky"  -  once a key is resolved it keeps
    /// its value even if a later refresh's VisibleCycles window doesn't currently contain
    /// that column (this is what keeps the online Step Name filter alive while the live
    /// sliding window briefly has no non-blank Step Name rows, e.g. an idle/standby period).
    /// That stickiness must not let a key from a structurally different, previously-loaded
    /// dataset leak into a brand new one, so this is called explicitly at every point where
    /// the underlying dataset is genuinely replaced rather than incrementally extended:
    /// startup load, offline workbook import, database wipe, and an online full re-seed (new
    /// workbook or an explicit Reset Configuration). It must NOT be called for ordinary
    /// online live-window updates (new rows merging in, sliding window trimming)  -  those are
    /// continuations of the same dataset and rely on the sticky behavior in RebuildHeaderCatalog().
    /// </summary>
    private void ResetHeaderKeys()
    {
        RecipeHeaderKey = null;
        StepHeaderKey = null;
        StepNameHeaderKey = null;
        AlarmHeaderKey = null;
        DurationHeaderKey = null;
    }

    /// <summary>
    /// Populates OnlineStepNameOptions from any set of cycles (used for both offline and online seeding).
    /// Records discovered names into _knownStepNames and rebuilds the dropdown from that
    /// full registry (not just this dataset), so previously-seen step names from another
    /// file/session keep appearing. Preserves previously checked items so toggling mode
    /// doesn't reset the filter.
    /// </summary>
    private void SeedStepNameOptionsFromCycles(IReadOnlyList<SterilizationCycle> cycles)
    {
        var stepNameKey = StepNameHeaderKey;
        if (string.IsNullOrWhiteSpace(stepNameKey))
        {
            stepNameKey = FindHeaderKeyInCycles(cycles, "STEPNAME");
            if (string.IsNullOrWhiteSpace(stepNameKey))
            {
                RebuildStepNameOptionsFromKnownNames();
                return;
            }
            StepNameHeaderKey = stepNameKey;
        }

        foreach (var v in cycles.Select(c => c.GetText(stepNameKey)).Where(v => !string.IsNullOrWhiteSpace(v)))
            _knownStepNames.Add(v!.Trim());

        RebuildStepNameOptionsFromKnownNames();
    }

    /// <summary>
    /// Populates OnlineStepNameOptions from the snapshot's distinct Step_Name values.
    /// Records discovered names into _knownStepNames and rebuilds the dropdown from that
    /// full registry, so step names already known from a prior offline import or online
    /// session still appear even if the *current* live file hasn't produced a row for them
    /// yet. Preserves previously checked items so toggling online->offline->online doesn't
    /// reset the filter. Called on the UI thread (inside SeedOnlineDashboardAsync which is
    /// awaited from the dispatcher).
    /// </summary>
    private void SeedOnlineStepNameOptions(IReadOnlyList<SterilizationCycle> snapshotCycles)
    {
        // On a fresh connect, StepNameHeaderKey is only resolved later by
        // RebuildHeaderCatalog() (called from RefreshAllVisuals(), which runs *after*
        // this method in SeedOnlineDashboardAsync). Relying on it here meant the very
        // first online connect always bailed out below with nothing populated, leaving
        // the Step Name dropdown permanently empty. Resolve it directly from the
        // snapshot rows instead so the very first connect populates correctly too.
        var stepNameKey = StepNameHeaderKey;
        if (string.IsNullOrWhiteSpace(stepNameKey))
        {
            stepNameKey = FindHeaderKeyInCycles(snapshotCycles, "STEPNAME")
                          ?? FindHeaderKeyInCycles(_onlineCycles, "STEPNAME")
                          ?? FindHeaderKeyInCycles(_offlineCycles, "STEPNAME");
            if (string.IsNullOrWhiteSpace(stepNameKey))
            {
                RebuildStepNameOptionsFromKnownNames();
                return;
            }
            StepNameHeaderKey = stepNameKey;
        }

        foreach (var v in snapshotCycles.Concat(_onlineCycles).Concat(_offlineCycles)
                     .Select(c => c.GetText(stepNameKey))
                     .Where(v => !string.IsNullOrWhiteSpace(v)))
            _knownStepNames.Add(v!.Trim());

        // NOTE: previously this bailed out (and even skipped the "All Steps"
        // placeholder) whenever the *current* dataset had no non-blank Step_Name
        // value. We now always rebuild from the persistent registry instead, so a
        // sparse/just-starting live file still shows every step name already known
        // from elsewhere  -  individual entries that are genuinely brand new simply
        // appear as real values arrive via AppendNewStepNameOptions.
        RebuildStepNameOptionsFromKnownNames();
    }

    /// <summary>
    /// Rebuilds OnlineStepNameOptions from the accumulated _knownStepNames registry rather
    /// than from whatever the currently-loaded dataset contains. This is what lets the
    /// dropdown offer every step name seen so far  -  e.g. from a full historical workbook
    /// imported offline  -  from the moment a sparser live file is connected, instead of only
    /// growing the list as each step happens to occur in the live window. Preserves
    /// previously-checked items so rebuilding doesn't reset the active filter.
    /// </summary>
    private void RebuildStepNameOptionsFromKnownNames()
    {
        HydrateKnownStepNamesFromLoadedCycles();

        var previouslyChecked = OnlineStepNameOptions
            .Where(o => !o.IsAll && o.IsChecked)
            .Select(o => o.DisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        OnlineStepNameOptions.Clear();
        var allOption = new OnlineStepNameOption("__ALL__", "All Steps", isAll: true, owner: this);
        OnlineStepNameOptions.Add(allOption);

        foreach (var name in _knownStepNames.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
        {
            var opt = new OnlineStepNameOption(name, name, isAll: false, owner: this);
            if (previouslyChecked.Contains(name))
                opt.SetCheckedSilently(true);
            OnlineStepNameOptions.Add(opt);
        }

        SyncAllStepsOption();
        OnPropertyChanged(nameof(OnlineStepNamesSummary));
    }

    private void HydrateKnownStepNamesFromLoadedCycles()
    {
        var rows = _onlineCycles.Concat(_offlineCycles).ToList();
        if (rows.Count == 0)
            return;

        var stepNameKey = StepNameHeaderKey;
        if (string.IsNullOrWhiteSpace(stepNameKey))
            stepNameKey = FindHeaderKeyInCycles(rows, "STEPNAME");
        if (string.IsNullOrWhiteSpace(stepNameKey))
            return;

        foreach (var value in rows
                     .Select(row => row.GetText(stepNameKey))
                     .Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            _knownStepNames.Add(value!.Trim());
        }
    }

    /// <summary>
    /// Called by OnlineStepNameOption when any checkbox changes.
    /// Keeps the "All Steps" header in sync and triggers a chart refresh.
    /// </summary>
    internal void OnStepNameFilterChanged(OnlineStepNameOption changed, bool isChecked)
    {
        if (changed.IsAll)
        {
            if (isChecked)
            {
                foreach (var o in OnlineStepNameOptions.Where(o => !o.IsAll))
                    o.SetCheckedSilently(true);
                foreach (var o in OnlineStepNameOptions.Where(o => !o.IsAll))
                    o.RaiseIsChecked();
            }
            else
            {
                foreach (var o in OnlineStepNameOptions.Where(o => !o.IsAll))
                    o.SetCheckedSilently(false);
                foreach (var o in OnlineStepNameOptions.Where(o => !o.IsAll))
                    o.RaiseIsChecked();
            }
        }
        else
        {
            // Individual step toggled -> update "All Steps" header.
            SyncAllStepsOption();
        }

        OnPropertyChanged(nameof(OnlineStepNamesSummary));
        RefreshAllVisuals();  // applies in both online and offline modes
    }

    private void SyncAllStepsOption()
    {
        var allOpt = OnlineStepNameOptions.FirstOrDefault(o => o.IsAll);
        if (allOpt is null) return;
        var individualOptions = OnlineStepNameOptions.Where(o => !o.IsAll).ToList();
        allOpt.SetCheckedSilently(individualOptions.Count == 0 || individualOptions.All(o => o.IsChecked));
        allOpt.RaiseIsChecked();
    }

    private bool AreAllStepNamesSelected()
    {
        if (OnlineStepNameOptions.FirstOrDefault(o => o.IsAll)?.IsChecked == true)
            return true;

        var individualOptions = OnlineStepNameOptions.Where(o => !o.IsAll).ToList();
        if (individualOptions.Count == 0)
            return true;

        return individualOptions.All(o => o.IsChecked);
    }

    private bool IsStepNameSelectionEmpty()
    {
        if (OnlineStepNameOptions.FirstOrDefault(o => o.IsAll)?.IsChecked == true)
            return false;

        var individualOptions = OnlineStepNameOptions.Where(o => !o.IsAll).ToList();
        return individualOptions.Count > 0 && individualOptions.All(o => !o.IsChecked);
    }

    /// <summary>
    /// Returns true when the row should be visible given the current step-name filter.
    /// Works in both online and offline modes.
    /// Always returns true when no individual steps are selected (= "All Steps" mode).
    /// </summary>
    private bool PassesStepNameFilter(SterilizationCycle cycle)
    {
        if (string.IsNullOrWhiteSpace(StepNameHeaderKey)) return true;
        if (OnlineStepNameOptions.FirstOrDefault(o => o.IsAll)?.IsChecked == true) return true;
        if (IsStepNameSelectionEmpty()) return false;
        var individualOptions = OnlineStepNameOptions.Where(o => !o.IsAll).ToList();
        var selected = individualOptions.Where(o => o.IsChecked).Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == individualOptions.Count) return true;
        var stepName = cycle.GetText(StepNameHeaderKey)?.Trim() ?? string.Empty;
        return selected.Contains(stepName);
    }

    private void EnsureStepSelectionMatchesRows(IReadOnlyList<SterilizationCycle> rows)
    {
        var selected = OnlineStepNameOptions
            .Where(option => !option.IsAll && option.IsChecked)
            .Select(option => option.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0 || string.IsNullOrWhiteSpace(StepNameHeaderKey)) return;

        var hasMatch = rows.Any(row => selected.Contains(
            row.GetText(StepNameHeaderKey)?.Trim() ?? string.Empty));
        if (hasMatch) return;

        foreach (var option in OnlineStepNameOptions.Where(option => !option.IsAll))
        {
            option.SetCheckedSilently(false);
            option.RaiseIsChecked();
        }
        SyncAllStepsOption();
        OnPropertyChanged(nameof(OnlineStepNamesSummary));
    }

    private void MergeKnownStepNames(IEnumerable<string> names)
    {
        var changed = false;
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (!string.IsNullOrWhiteSpace(name) &&
                !string.Equals(name, "STR34_Step_Name", StringComparison.OrdinalIgnoreCase))
            {
                changed |= _knownStepNames.Add(name);
            }
        }

        if (changed || OnlineStepNameOptions.Count == 0)
            RebuildStepNameOptionsFromKnownNames();
    }

    // Keep the old name as an alias so online-path callers compile without changes.
    private bool PassesOnlineStepNameFilter(SterilizationCycle cycle) => PassesStepNameFilter(cycle);

    private void StopOnlineMonitoring()
    {
        if (_onlineFileWatcher is not null)
        {
            _onlineFileWatcher.EnableRaisingEvents = false;
            _onlineFileWatcher.Changed -= OnOnlineFileChanged;
            _onlineFileWatcher.Created -= OnOnlineFileChanged;
            _onlineFileWatcher.Renamed -= OnOnlineFileRenamed;
            _onlineFileWatcher.Dispose();
            _onlineFileWatcher = null;
        }

        _onlineProcessorCts?.Cancel();
        _onlineProcessorCts?.Dispose();
        _onlineProcessorCts = null;
        _onlineProcessorTask = null;
        _onlineInferenceProcessorTask = null;
        _onlinePersistenceProcessorTask = null;
        _onlineReadPumpTask = null;

        while (_onlineCycleQueue.TryDequeue(out _)) { }
        while (_onlineInferenceQueue.TryDequeue(out _)) { }
        while (_onlinePersistenceQueue.TryDequeue(out _)) { }

        // Every queue above has a matching SemaphoreSlim signal. Only the read
        // signal used to be drained here, so a wake-up that had already been
        // released but not yet consumed when Stop was called (a very normal race
        // during a quick online/offline/online toggle) left stale "credit" behind.
        // The next session's pump would then fall straight through its first
        // WaitAsync with an empty queue, which is harmless once, but the credit
        // can also compound across repeated toggles and mask a real new signal,
        // making the pipeline appear to stop responding to genuinely new rows.
        while (_onlineReadSignal.CurrentCount > 0)
            _onlineReadSignal.Wait(0);
        while (_onlineQueueSignal.CurrentCount > 0)
            _onlineQueueSignal.Wait(0);
        while (_onlineInferenceSignal.CurrentCount > 0)
            _onlineInferenceSignal.Wait(0);
        while (_onlinePersistenceSignal.CurrentCount > 0)
            _onlinePersistenceSignal.Wait(0);
    }

    /// <summary>
    /// Called when the user switches to offline mode.
    /// Reloads the full cycle dataset from SQLite so the offline view shows all
    /// accumulated data  -  not just the sliding-window slice that was in memory.
    /// If an online "now" anchor was captured (see IsOnline setter), offline
    /// jumps to that same date/time window instead of independently picking the
    /// latest date in the full offline dataset  -  so the user sees the same data
    /// they were just viewing in online mode.
    /// </summary>
    private async Task ReloadOfflineCyclesAsync()
    {
        try
        {
            if (_keepOfflineEmptyAfterReset)
            {
                // Clearing only the rendered chart series here (as before) left
                // _offlineCycles/_offlineMlPredictionRows populated with the last
                // dataset. Any later trigger that recomputes visuals straight from
                // those fields - e.g. SelectTimeRange, which calls RefreshAllVisuals()
                // directly - would then repopulate the "reset" chart the moment the
                // user picked a different time range, even though the range itself
                // had nothing to do with it. Clear the backing data too so every
                // refresh path stays empty until new data is actually seeded.
                _offlineCycles = new List<SterilizationCycle>();
                _offlineMlPredictionRows = new List<AnomalyPredictionRow>();

                if (Application.Current?.Dispatcher is { } resetDispatcher)
                {
                    await resetDispatcher.InvokeAsync(() =>
                    {
                        AnalysisDataSignature = string.Empty;
                        SafeClearMainChartSeries();
                        OfflineMainChartSeries.Clear();
                        ChartLegendItems.Clear();
                        AlertTiles.Clear();
                        XLabels = Array.Empty<string>();
                        XAxisMin = double.NaN;
                        XAxisMax = double.NaN;
                        YAxisMin = double.NaN;
                        YAxisMax = double.NaN;
                        OfflineXAxisSections = new SectionsCollection();
                        OnlineXAxisSections = new SectionsCollection();
                        MlDetectionStatus = "No inference in current view";
                        MlDetectionStatusColor = "#777777";
                        OnPropertyChanged(nameof(XLabels));
                        OnPropertyChanged(nameof(XAxisMin));
                        OnPropertyChanged(nameof(XAxisMax));
                        OnPropertyChanged(nameof(YAxisMin));
                        OnPropertyChanged(nameof(YAxisMax));
                        OnPropertyChanged(nameof(OfflineXAxisSections));
                        OnPropertyChanged(nameof(OnlineXAxisSections));
                        OnPropertyChanged(nameof(ActiveMainChartSeries));
                        OnPropertyChanged(nameof(HasRenderableSeries));
                        OnPropertyChanged(nameof(EmptyStateMessage));
                        OnPropertyChanged(nameof(MlDetectionStatus));
                        OnPropertyChanged(nameof(MlDetectionStatusColor));
                        DatabaseConnectionStatus = "SQLite connected. Offline view reset.";
                        DatabaseConnectionColor = "#3BCB78";
                    }, DispatcherPriority.Background);
                }
                return;
            }

            var allCycles = await Task.Run(() => _dataService.LoadExistingCyclesAsync());
            if (Application.Current?.Dispatcher is { } d)
            {
                await d.InvokeAsync(() =>
                {
                    _offlineCycles = allCycles;
                    AnalysisDataSignature = string.Empty;   // force full visual rebuild

                    // Seed the step-name filter from the full offline dataset so the
                    // dropdown remains populated (and existing selections preserved)
                    // when switching from online back to offline mode.
                    SeedStepNameOptionsFromCycles(allCycles);
                    EnsureStepSelectionMatchesRows(allCycles);

                    if (!_offlineSyncAnchor.HasValue && _useDbLatestAsSyncAnchorFallback && _offlineCycles.Count > 0)
                    {
                        _offlineSyncAnchor = _offlineCycles.Max(c => c.RecordedAt);
                    }
                    _useDbLatestAsSyncAnchorFallback = false;

                    if (_offlineSyncAnchor.HasValue &&
                        _offlineCycles.Any(c => c.RecordedAt.Date == _offlineSyncAnchor.Value.Date))
                    {
                        // Show the same date online was on  -  keep _offlineSyncAnchor set
                        // so ApplyTimeRange anchors the time-range window to the same
                        // "now" point online was using.
                        SelectedChartDate = _offlineSyncAnchor.Value.Date;
                    }
                    else
                    {
                        // No usable anchor (e.g. nothing was ever read online, or that
                        // date isn't in the stored data)  -  fall back to existing behavior.
                        _offlineSyncAnchor = null;
                        EnsureSelectedChartDate();
                    }

                    RefreshAllVisuals();
                    DatabaseConnectionStatus = $"SQLite connected. {allCycles.Count} rows available (offline).";
                    DatabaseConnectionColor = "#3BCB78";
                }, DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            LastActionMessage = $"Could not reload offline data: {ex.Message}";
        }
    }

    private void OnOnlineFileChanged(object sender, FileSystemEventArgs e)
        => ScheduleOnlineDeltaRead(e.FullPath);

    private void OnOnlineFileRenamed(object sender, RenamedEventArgs e)
    {
        _activeWorkbookPath = e.FullPath;
        OnPropertyChanged(nameof(OnlineWatchFilePath));
        OnPropertyChanged(nameof(OnlineWatchFileName));
        OnPropertyChanged(nameof(HasOnlineWatchFile));
        ScheduleOnlineDeltaRead(e.FullPath);
    }

    /// <summary>
    /// Wakes the single delta-reader pump. Multiple notifications collapse into
    /// one pending wake without delaying an already-running read.
    /// </summary>
    private void ScheduleOnlineDeltaRead(string path)
    {
        if (!IsOnline || !WatchNewRowsData) return;

        _activeWorkbookPath = path;
        if (_onlineReadSignal.CurrentCount == 0)
            _onlineReadSignal.Release();
    }

    private async Task ProcessOnlineReadPumpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _onlineReadSignal.WaitAsync(TimeSpan.FromMilliseconds(500), ct);

                var path = _activeWorkbookPath;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    await ReadOnlineDeltaAsync(path, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // A single bad read (e.g. the workbook briefly locked mid-save) must not
                // take down the whole pump for the rest of the session - log it and keep
                // polling. Previously an exception here escaped the loop entirely and the
                // background Task simply died, silently freezing live monitoring until the
                // next full Start/Stop cycle.
                DiagLogger.Write($"ProcessOnlineReadPumpAsync error: {ex}");
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ReadOnlineDeltaAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return;

        await _onlineDeltaGate.WaitAsync(ct);
        try
        {
            var importer = new WorkbookImportService();
            var delta = await Task.Run(
                () => importer.ImportNewRows(path, _onlineSheetRowPositions), ct);

            if (!delta.Success)
            {
                LastActionMessage = delta.Error ?? "Live workbook is not ready yet; retrying on the next update.";
                return;
            }

            // Advance the row-position cursor only after a successful read. A
            // transient half-written workbook must not roll the cursor backward
            // or forward; the next tick will retry the same unseen rows.
            _onlineSheetRowPositions = new Dictionary<string, int>(
                delta.ImportedSheetRowPositions, StringComparer.OrdinalIgnoreCase);

            if (delta.ImportedCycles.Count == 0) return;
            _onlineCycleQueue.Enqueue(delta.ImportedCycles);
            _onlineQueueSignal.Release();
        }
        finally { _onlineDeltaGate.Release(); }
    }

    // The chart and inference are updated before persistence so storage latency
    // cannot make live monitoring appear to start and stop.
    private async Task ProcessOnlineCycleQueueAsyncFast(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _onlineQueueSignal.WaitAsync(ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                while (_onlineCycleQueue.TryDequeue(out var batch))
                {
                    List<SterilizationCycle> appendedRows = [];
                    await Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        appendedRows = MergeOnlineCycles(batch, refreshVisuals: false);
                        LastActionMessage = appendedRows.Count > 0
                            ? $"Online: +{appendedRows.Count} new row(s) - total {VisibleCycles.Count}."
                            : $"Online: duplicate update ignored - total {VisibleCycles.Count}.";
                    }, DispatcherPriority.Normal, ct);

                    var path = _activeWorkbookPath;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && appendedRows.Count > 0)
                    {
                        ScheduleOnlineVisualRefresh();
                        _onlineInferenceQueue.Enqueue(appendedRows.OrderBy(row => row.RecordedAt).ToList());
                        _onlineInferenceSignal.Release();
                    }

                    _onlinePersistenceQueue.Enqueue(batch);
                    _onlinePersistenceSignal.Release();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Same reasoning as the read pump: one bad batch (e.g. a dispatcher call
                // racing a mode switch) must not permanently stop the live chart and ML
                // pipeline for the rest of the session.
                DiagLogger.Write($"ProcessOnlineCycleQueueAsyncFast error: {ex}");
            }
        }
    }

    private async Task ProcessOnlineInferenceQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _onlineInferenceSignal.WaitAsync(ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                var rowsToScore = new List<SterilizationCycle>();
                while (_onlineInferenceQueue.TryDequeue(out var rowBatch))
                {
                    if (rowBatch.Count > 0)
                        rowsToScore.AddRange(rowBatch);
                }

                if (rowsToScore.Count == 0)
                    continue;

                var path = _activeWorkbookPath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;

                rowsToScore = rowsToScore
                    .GroupBy(row => $"{row.SheetName}|{row.RecordedAt.Ticks}|{row.SourceWorkbookName}", StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderBy(row => row.RecordedAt)
                    .ToList();

                await Application.Current.Dispatcher.InvokeAsync(
                    () => LastActionMessage = $"Running ML anomaly detection for {rowsToScore.Count} online live row(s)...",
                    DispatcherPriority.Background,
                    ct);

                var result = await _anomalyInferenceService.RunAsync(path, rowsToScore, isOnlineMode: true, ct);

                await Application.Current.Dispatcher.InvokeAsync(
                    () => ApplyMlInferenceResult(result, isOnlineMode: true, refreshVisuals: false),
                    DispatcherPriority.Background,
                    ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // A single failed inference call (worker restart, transient timeout, a
                // step with no trained model, etc.) previously escaped this loop and
                // killed the background Task outright - after that, no amount of mode
                // switching would bring ML detection back until the app restarted.
                // Log it and keep scoring subsequent rows instead.
                DiagLogger.Write($"ProcessOnlineInferenceQueueAsync error: {ex}");
                await Application.Current.Dispatcher.InvokeAsync(
                    () => LastActionMessage = $"Live ML inference hit a transient error and will retry on the next row: {ex.Message}",
                    DispatcherPriority.Background);
            }
        }
    }

    private void ScheduleOnlineVisualRefresh()
    {
        if (_onlineVisualRefreshPending)
            return;

        _onlineVisualRefreshPending = true;
        _ = Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _onlineVisualRefreshPending = false;
            RefreshAllVisuals();
        }, DispatcherPriority.Background);
    }

    private async Task ProcessOnlinePersistenceQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _onlinePersistenceSignal.WaitAsync(ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                while (_onlinePersistenceQueue.TryDequeue(out var batch))
                {
                    try
                    {
                        await _dataService.SaveCyclesAsync(batch);
                    }
                    catch (Exception ex)
                    {
                        await Application.Current.Dispatcher.InvokeAsync(
                            () => LastActionMessage = $"Live rows displayed; database save failed: {ex.Message}",
                            DispatcherPriority.Background,
                            ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                DiagLogger.Write($"ProcessOnlinePersistenceQueueAsync error: {ex}");
            }
        }
    }

    /// <summary>
    /// Adds any step names seen in newly-arrived live rows that aren't already in
    /// OnlineStepNameOptions. Unlike SeedOnlineStepNameOptions, this never clears or
    /// resets existing entries/selections  -  it only appends, so a live feed that
    /// starts emitting a step name not present in the initial connect snapshot (e.g.
    /// a workbook that begins mid-recipe) still ends up selectable without disturbing
    /// whatever the user already checked.
    /// </summary>
    private void AppendNewStepNameOptions(IReadOnlyList<SterilizationCycle> newRows)
    {
        if (newRows.Count == 0) return;

        var stepNameKey = StepNameHeaderKey;
        if (string.IsNullOrWhiteSpace(stepNameKey))
        {
            stepNameKey = FindHeaderKeyInCycles(newRows, "STEPNAME");
            if (string.IsNullOrWhiteSpace(stepNameKey)) return;
            StepNameHeaderKey = stepNameKey;
        }

        var countBefore = _knownStepNames.Count;
        foreach (var v in newRows.Select(c => c.GetText(stepNameKey)).Where(v => !string.IsNullOrWhiteSpace(v)))
            _knownStepNames.Add(v!.Trim());

        // Rebuild whenever the column was just newly discovered (dropdown was still
        // completely empty  -  e.g. workbook started with zero rows) or a genuinely new
        // step name showed up; avoids needless UI churn on every live row otherwise.
        if (OnlineStepNameOptions.Count == 0 || _knownStepNames.Count != countBefore)
            RebuildStepNameOptionsFromKnownNames();
    }
    /// <summary>
    /// Appends incoming cycles to the visible set.
    /// Enforces the LiveChartWindow sliding window so the chart scrolls
    /// like an ECG / live stock feed.
    /// Automatically advances the selected date to track the latest data.
    /// </summary>
    private List<SterilizationCycle> MergeOnlineCycles(IEnumerable<SterilizationCycle> incoming, bool refreshVisuals = true)
    {
        var existingKeys = VisibleCycles
            .Select(c => $"{c.SheetName}|{c.RecordedAt.Ticks}|{c.SourceWorkbookName}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var appended = incoming
            .Where(c => existingKeys.Add($"{c.SheetName}|{c.RecordedAt.Ticks}|{c.SourceWorkbookName}"))
            .OrderBy(c => c.RecordedAt)
            .ToList();

        if (appended.Count == 0) return [];

        _keepOfflineEmptyAfterReset = false;
        SaveUserSettings();
        AppendNewStepNameOptions(appended);

        var merged = VisibleCycles
            .Concat(appended)
            .OrderBy(c => c.RecordedAt)
            .ThenBy(c => c.SheetIndex)
            .ToList();

        // Sliding window  -  keep the chart window tight.
        if (merged.Count > LiveChartWindow)
            merged = merged.Skip(merged.Count - LiveChartWindow).ToList();

        VisibleCycles = merged;

        // Auto-advance date selector to follow the live feed.
        var latestDate = VisibleCycles[^1].RecordedAt.Date;
        if (_selectedChartDate != latestDate)
        {
            _selectedChartDate = latestDate;
            OnPropertyChanged(nameof(SelectedChartDate));
            OnPropertyChanged(nameof(SelectedChartDateText));
        }

        EnsureSelectedChartDate();
        if (refreshVisuals)
            RefreshAllVisuals();
        return appended;
    }

    /// <summary>
    /// Merges ML prediction rows loaded from a pre-built JSON file into the
    /// offline prediction store. Only accepts rows whose timestamp matches a
    /// cycle in scopeRows (ensuring we don't mix predictions from a different
    /// workbook). Triggers a visual refresh so alerts appear immediately.
    /// </summary>
    private void MergeOfflineMlResults(
        AnomalyInferenceResult result,
        IReadOnlyList<SterilizationCycle> scopeRows)
    {
        if (!result.Success || result.Rows.Count == 0) return;

        MergeKnownStepNames(result.StepNames);

        // Timestamp-filter: only keep predictions whose timestamps appear in scopeRows
        var scopeSeconds = scopeRows
            .Select(c => c.RecordedAt.AddTicks(-(c.RecordedAt.Ticks % TimeSpan.TicksPerSecond)))
            .ToHashSet();

        var filteredRows = result.Rows
            .Where(r => !r.Timestamp.HasValue ||
                        scopeSeconds.Contains(r.Timestamp.Value.AddTicks(-(r.Timestamp.Value.Ticks % TimeSpan.TicksPerSecond))))
            .ToList();

        var existingByIdentity = _offlineMlPredictionRows
            .ToDictionary(PredictionIdentity, r => r, StringComparer.OrdinalIgnoreCase);

        foreach (var r in filteredRows)
            existingByIdentity[PredictionIdentity(r)] = r;

        _offlineMlPredictionRows = existingByIdentity.Values
            .OrderBy(r => r.Timestamp)
            .ToList();

        var anomalyCount = _offlineMlPredictionRows.Count(r => r.Anomaly);
        MlDetectionStatus = anomalyCount > 0 ? "Anomaly detected" : "Normal";
        MlDetectionStatusColor = anomalyCount > 0 ? "#E53935" : "#32C766";
        LastActionMessage = anomalyCount > 0
            ? $"ML: {anomalyCount} anomaly row(s) found in imported predictions."
            : "ML: No anomaly rows in imported predictions.";
        SavePredictionCache();
        RefreshAllVisuals();
    }

    private async Task RefreshMlInferenceAsync(
        string workbookPath,
        bool isOnlineMode,
        IReadOnlyList<SterilizationCycle> scopeRows)
    {
        if (scopeRows.Count == 0)
        {
            if (isOnlineMode)
                _onlineMlPredictionRows = [];
            else
                _offlineMlPredictionRows = [];
            MlDetectionStatus = "Waiting for data";
            MlDetectionStatusColor = "#777777";
            RefreshAllVisuals();
            return;
        }

        var modeLabel = isOnlineMode ? "online live rows" : "offline imported data";
        LastActionMessage = $"Running ML anomaly detection for {modeLabel}...";

        var result = await _anomalyInferenceService.RunAsync(workbookPath, scopeRows, isOnlineMode);
        ApplyMlInferenceResult(result, isOnlineMode);
    }

    private void ApplyMlInferenceResult(AnomalyInferenceResult result, bool isOnlineMode, bool refreshVisuals = true)
    {
        if (!result.Success)
        {
            LastActionMessage = result.Error ?? "ML anomaly detection failed.";
            MlDetectionStatus = "Inference unavailable";
            MlDetectionStatusColor = "#D68A00";
            return;
        }

        MergeKnownStepNames(result.StepNames);

        if (isOnlineMode)
        {
            var existingByTime = new Dictionary<string, AnomalyPredictionRow>(StringComparer.OrdinalIgnoreCase);
            var noTimestampRows = new List<AnomalyPredictionRow>();

            foreach (var r in _onlineMlPredictionRows)
            {
                if (r.Timestamp.HasValue)
                {
                    existingByTime[PredictionIdentity(r)] = r;
                }
                else
                {
                    noTimestampRows.Add(r);
                }
            }

            foreach (var r in result.Rows)
            {
                if (r.Timestamp.HasValue)
                {
                    existingByTime[PredictionIdentity(r)] = r;
                }
                else
                {
                    noTimestampRows.Add(r);
                }
            }

            var mergedRows = existingByTime.Values
                .OrderBy(r => r.Timestamp)
                .ToList();

            mergedRows.AddRange(noTimestampRows);

            // Bound how far back we keep online predictions in memory. Without this,
            // a session left running for hours accumulates every anomaly row ever
            // scored, which both grows memory/CPU cost over time and widens the pool
            // of rows that AddAnomalyPointSeries has to consider (and could
            // mismatch against) on every chart refresh. 24h is the longest online
            // time-range option in the UI, so 48h leaves comfortable headroom.
            var cutoff = DateTime.Now.AddHours(-48);
            _onlineMlPredictionRows = mergedRows
                .Where(r => !r.Timestamp.HasValue || r.Timestamp.Value >= cutoff)
                .ToList();
        }
        else
        {
            // Merge rather than overwrite: when importing multiple workbooks,
            // RefreshMlInferenceAsync now runs once per file (see ImportWorkbook),
            // so a plain assignment here would leave only the last file's
            // predictions in place and silently drop every earlier file's results.
            var existingByIdentity = _offlineMlPredictionRows
                .ToDictionary(PredictionIdentity, r => r, StringComparer.OrdinalIgnoreCase);

            foreach (var r in result.Rows)
            {
                existingByIdentity[PredictionIdentity(r)] = r;
            }

            _offlineMlPredictionRows = existingByIdentity.Values
                .OrderBy(r => r.Timestamp)
                .ToList();
        }

        SavePredictionCache();

        var anomalyCount = result.Rows.Count(row => row.Anomaly);
        var latestOnlinePrediction = isOnlineMode
            ? result.Rows
                .Where(row => row.Timestamp.HasValue)
                .OrderBy(row => row.Timestamp)
                .LastOrDefault()
            : null;
        var latest = result.Rows
            .Where(row => row.IsScored && row.Timestamp.HasValue)
            .OrderBy(row => row.Timestamp)
            .LastOrDefault();
        if (latestOnlinePrediction is { InCycle: false })
        {
            // Genuinely outside a cycle - "Monitoring only" is correct here.
            MlDetectionStatus = $"Monitoring only - {latestOnlinePrediction.Timestamp!.Value:HH:mm:ss}";
            MlDetectionStatusColor = "#777777";
        }
        else if (latest is not null)
        {
            // A recent row was actually scored (even if the very newest raw row landed
            // on an unmapped transition step) - show that verdict instead of masking
            // it with "Monitoring only".
            MlDetectionStatus = latest.Anomaly
                ? $"Anomaly - {latest.Timestamp:HH:mm:ss}"
                : $"Normal - {latest.Timestamp:HH:mm:ss}";
            MlDetectionStatusColor = latest.Anomaly ? "#E53935" : "#32C766";
        }
        else if (latestOnlinePrediction is { IsScored: false })
        {
            // In-cycle, but nothing in this batch has been scored yet.
            MlDetectionStatus = $"Monitoring only - {latestOnlinePrediction.Timestamp!.Value:HH:mm:ss}";
            MlDetectionStatusColor = "#777777";
        }
        else if (isOnlineMode)
        {
            var latestLiveTimestamp = VisibleCycles.Count > 0
                ? VisibleCycles.Max(row => row.RecordedAt)
                : (DateTime?)null;
            MlDetectionStatus = latestLiveTimestamp.HasValue
                ? $"Monitoring only - {latestLiveTimestamp:HH:mm:ss}"
                : "Monitoring only";
            MlDetectionStatusColor = "#777777";
        }
        else
        {
            MlDetectionStatus = anomalyCount > 0 ? "Anomaly detected" : "Normal";
            MlDetectionStatusColor = anomalyCount > 0 ? "#E53935" : "#32C766";
        }
        LastActionMessage = anomalyCount > 0
            ? $"ML anomaly detection found {anomalyCount} anomaly row(s)."
            : "ML anomaly detection completed with no anomaly rows.";
        if (refreshVisuals)
            RefreshAllVisuals();
        else if (isOnlineMode)
            ScheduleOnlineVisualRefresh();
    }

    private static string PredictionIdentity(AnomalyPredictionRow row)
        => $"{row.RowIndex}|{row.Timestamp?.Ticks ?? 0}|{row.CycleId}|{row.Step}|{row.StepName}";

    private static string CycleIdentity(SterilizationCycle row)
        => $"{row.SheetName}|{row.RecordedAt.Ticks}|{row.SourceWorkbookName}|{row.SheetIndex}";

    private void EnsureSelectedChartDate()
    {
        if (VisibleCycles.Count == 0)
        {
            SelectedChartDate ??= DateTime.Today;
            return;
        }
        var latest = VisibleCycles.Max(c => c.RecordedAt).Date;
        var hasData = SelectedChartDate.HasValue &&
                       VisibleCycles.Any(c => c.RecordedAt.Date == SelectedChartDate.Value.Date);
        if (!hasData) SelectedChartDate = latest;
    }

    private sealed class DashboardUserSettings
    {
        public string? OnlineWatchFilePath { get; set; }
        public bool WatchNewRowsData { get; set; }
    }

    private sealed class PredictionCache
    {
        public List<AnomalyPredictionRow> OfflineRows { get; set; } = [];
        public List<AnomalyPredictionRow> OnlineRows { get; set; } = [];
    }

    private void LoadUserSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var settings = JsonSerializer.Deserialize<DashboardUserSettings>(File.ReadAllText(_settingsPath));
            if (settings is null) return;
            if (!string.IsNullOrWhiteSpace(settings.OnlineWatchFilePath))
                _activeWorkbookPath = settings.OnlineWatchFilePath;
            _watchNewRowsData = settings.WatchNewRowsData;
        }
        catch
        {
        }
    }

    private void SaveUserSettings()
    {
        try
        {
            Directory.CreateDirectory(_appRoot);
            var settings = new DashboardUserSettings
            {
                OnlineWatchFilePath = _activeWorkbookPath,
                WatchNewRowsData = _watchNewRowsData
            };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings));
        }
        catch
        {
        }
    }

    private void LoadPredictionCache()
    {
        try
        {
            if (!File.Exists(_predictionCachePath)) return;
            var cache = JsonSerializer.Deserialize<PredictionCache>(File.ReadAllText(_predictionCachePath));
            if (cache is null) return;
            _offlineMlPredictionRows = cache.OfflineRows
                .OrderBy(row => row.Timestamp ?? row.InferredAt ?? DateTime.MinValue)
                .ToList();
            _onlineMlPredictionRows = cache.OnlineRows
                .OrderBy(row => row.Timestamp ?? row.InferredAt ?? DateTime.MinValue)
                .ToList();
        }
        catch
        {
            _offlineMlPredictionRows = [];
            _onlineMlPredictionRows = [];
        }
    }

    private void SavePredictionCache()
    {
        try
        {
            Directory.CreateDirectory(_appRoot);
            var cache = new PredictionCache
            {
                OfflineRows = _offlineMlPredictionRows,
                OnlineRows = _onlineMlPredictionRows
            };
            File.WriteAllText(_predictionCachePath, JsonSerializer.Serialize(cache));
        }
        catch
        {
        }
    }

    private void MergeCachedPredictionsForLoadedRows(IReadOnlyList<SterilizationCycle> loadedRows)
    {
        if (loadedRows.Count == 0) return;

        var loadedSeconds = loadedRows
            .Select(row => row.RecordedAt.AddTicks(-(row.RecordedAt.Ticks % TimeSpan.TicksPerSecond)))
            .ToHashSet();

        var cachedRows = _offlineMlPredictionRows
            .Concat(_onlineMlPredictionRows)
            .Where(row => row.Timestamp.HasValue && loadedSeconds.Contains(row.Timestamp.Value.AddTicks(-(row.Timestamp.Value.Ticks % TimeSpan.TicksPerSecond))))
            .GroupBy(PredictionIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .OrderBy(row => row.Timestamp ?? row.InferredAt ?? DateTime.MinValue)
            .ToList();

        if (cachedRows.Count > 0)
            _offlineMlPredictionRows = cachedRows;
    }
    private void ApplyOfflineRestoredSessionDefaults()
    {
        _showRepresentations = true;
        foreach (var range in TimeRangeOptions)
            range.IsSelected = string.Equals(range.Label, "5m", StringComparison.OrdinalIgnoreCase);

        _selectedRepresentation = ChartRepresentations.FirstOrDefault(option => option.Key == "timeline");
        _selectedChartDate = _offlineCycles.Count == 0
            ? DateTime.Today
            : _offlineCycles.Max(cycle => cycle.RecordedAt).Date;
        _selectedCycleKeys.Clear();
        _selectedCycleKeys.Add("__ALL__");
        SelectAllSensorHeadersSilently();

        OnPropertyChanged(nameof(SelectedRepresentation));
        OnPropertyChanged(nameof(SelectedMetricsSummary));
        OnPropertyChanged(nameof(SelectedChartDate));
        OnPropertyChanged(nameof(SelectedChartDateText));
        OnPropertyChanged(nameof(CurrentRangeLabel));
    }
    /// <summary>
    /// Applied after a fresh offline data load (startup load from SQLite, or
    /// Import Workbook). Per requirements, offline mode must NOT auto-open a
    /// representation/report and must default to today's date with the 5m
    /// time range, regardless of what dates/ranges the imported data contains
    /// or what was previously selected. The user must explicitly pick a
    /// comparison view, sensor headers, and/or date for a report to render.
    /// </summary>
    private void ApplyOfflineFreshLoadDefaults()
    {
        _showRepresentations = false;

        foreach (var r in TimeRangeOptions)
            r.IsSelected = string.Equals(r.Label, "5m", StringComparison.OrdinalIgnoreCase);

        _selectedChartDate = DateTime.Today;
        _selectedRepresentation = null;
        foreach (var option in ComparisonMetricOptions)
            option.SetSelectedSilently(false);
        _selectedMetric = null;

        _offlineSyncAnchor = null;
        _offlineSyncWindowStart = null;
        _offlineSyncWindowEnd = null;
        _offlineSyncDuration = null;
        _useDbLatestAsSyncAnchorFallback = false;

        OnPropertyChanged(nameof(SelectedRepresentation));
        OnPropertyChanged(nameof(SelectedChartDate));
        OnPropertyChanged(nameof(SelectedChartDateText));
        OnPropertyChanged(nameof(AvailableDateStart));
        OnPropertyChanged(nameof(AvailableDateEnd));
        OnPropertyChanged(nameof(CurrentRangeLabel));
    }

    public sealed class AlertSensorFilterOption : ObservableObject
    {
        private readonly SterilizationDashboardViewModel _owner;
        private bool _isChecked = true;

        public AlertSensorFilterOption(string key, string displayName, bool isAll, SterilizationDashboardViewModel owner)
        {
            Key = key;
            DisplayName = displayName;
            IsAll = isAll;
            _owner = owner;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public bool IsAll { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (SetProperty(ref _isChecked, value))
                    _owner.OnAlertSensorFilterChanged(this);
            }
        }

        internal void SetCheckedSilently(bool value) => _isChecked = value;
        internal void RaiseIsChecked() => OnPropertyChanged(nameof(IsChecked));
    }
    /// <summary>
    /// One entry in the online step-name filter dropdown.
    /// IsChecked drives multi-select; IsAll marks the "All Steps" header item.
    /// </summary>
    public sealed class OnlineStepNameOption : ObservableObject
    {
        private readonly SterilizationDashboardViewModel? _owner;
        private bool _isChecked;

        public OnlineStepNameOption(string key, string displayName, bool isAll, SterilizationDashboardViewModel? owner = null)
        {
            Key = key;
            DisplayName = displayName;
            IsAll = isAll;
            _owner = owner;
            _isChecked = true;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public bool IsAll { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (SetProperty(ref _isChecked, value))
                    _owner?.OnStepNameFilterChanged(this, value);
            }
        }

        public void SetCheckedSilently(bool value) { _isChecked = value; }
        public void RaiseIsChecked() => OnPropertyChanged(nameof(IsChecked));
        public override string ToString() => DisplayName;
    }
}