using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using W3Studio.Controls;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class MainWindow : Window
{
    private WorkspaceSettings _settings = new();
    private readonly WarcraftBaseDataService _baseDataService = new();
    private readonly BlpIconService _blpIconService = new();
    private readonly MapMpqService _mapMpqService;
    private readonly JassCompilerService _compilerService = new();

    private MapProject? _currentProject;
    private TriggerNode? _activeTriggerNode;
    private bool _suppressEditorEvents;

    private readonly ObservableCollection<CompilerDiagnostic> _diagnostics = new();
    private readonly ObservableCollection<CompilerDiagnostic> _globalSearchResults = new();

    private readonly TerrainBrushOptions _terrainBrush = new();
    private readonly TerrainStrokeState _terrainStroke = new();
    private readonly EditorUndoService _undoService = new();
    private byte[]? _terrainStrokeSnapshot;
    private Dictionary<int, byte>? _pathingStrokeSnapshot;
    private (int MinSx, int MinSy, int MaxSx, int MaxSy)? _pathingStrokeBounds;
    private readonly List<Button> _terrainTextureButtons = new();
    private readonly JassIdeAttachment _mainCodeIde;
    private bool _suppressTerrainUiEvents;
    private static readonly string[] LightingPresets = ["Dawn", "Noon", "Dusk", "Midnight"];
    private int _lightingPresetIndex = 1; // Noon
    private int _gridLevel = 0; // WE 1.27b G cycle: 0=Off, 1=Small 128, 2=Medium 512, 3=Large 2048
    private int _terrainViewMode = 0; // WE 1.27b T cycle: 0=Textured, 1=Wireframe, 2=Hidden
    private static readonly (string Key, string Label)[] SkyPresets =
    [
        ("auto", "Auto (Map)"),
        ("none", "None"),
        ("lordaeron_summer", "Lordaeron Summer"),
        ("lordaeron_fall", "Lordaeron Fall"),
        ("lordaeron_winter", "Lordaeron Winter"),
        ("dalaran", "Dalaran"),
        ("felwood", "Felwood"),
        ("outland", "Outland"),
        ("fogged", "Fogged"),
        ("blizzard", "Blizzard"),
        ("generic", "Generic Sky")
    ];
    private int _skyPresetIndex = 0; // Auto (Map)

    public MainWindow()
    {
        InitializeComponent();
        _mapMpqService = new MapMpqService(_baseDataService, _blpIconService);

        CodeEditor.SyntaxHighlighting = VjassSyntaxHighlighter.GetDefinition();
        _mainCodeIde = new JassIdeAttachment(CodeEditor, null, _settings);
        Closed += (_, _) => _mainCodeIde.Dispose();
        GridDiagnostics.ItemsSource = _diagnostics;
        GridGlobalSearchResults.ItemsSource = _globalSearchResults;

        MapViewport.InitializeServices(_baseDataService, _blpIconService);
        MapViewport.CursorMovedOnMap += MapViewport_CursorMovedOnMap;
        MapViewport.SelectionChanged += MapViewport_SelectionChanged;
        MapViewport.CameraChanged += MapViewport_CameraChanged;
        MapViewport.MinimapUpdated += () =>
        {
            if (ImgSidebarMinimap != null)
                ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
        };

        Map3DViewport.SetContext(_blpIconService, null);
        Map3DViewport.CameraViewChanged += Map3DViewport_CameraViewChanged;
        Map3DViewport.TerrainBrushDabReceived += Map3DViewport_TerrainBrushDabReceived;
        Map3DViewport.TerrainBrushStrokeEnded += CommitTerrainStrokeUndo;
        Map3DViewport.TerrainEyedropperPicked += Map3DViewport_TerrainEyedropperPicked;
        Map3DViewport.MapLoadedSuccess += () =>
        {
            SyncTerrainBrushToViewport();
            Sync3DLayersAndRegions();
            Sync3DPathingMetadata();
            Sync3DEditorMode();
            Map3DViewport.SetLightingPreset(LightingPresets[_lightingPresetIndex]);
            Map3DViewport.SetSkyModel(SkyPresets[_skyPresetIndex].Key);
        };
        _undoService.HistoryChanged += UpdateUndoRedoMenuState;
        InitializeEntityEditorControls();
        Wire3DEntityViewportEvents();

        EmbeddedObjectEditor.InitializeServices(_baseDataService, _blpIconService);
        EmbeddedObjectEditor.RequestOpenStandaloneWindow += OpenStandaloneObjectEditorWindow;
        EmbeddedObjectEditor.RequestOpenIconManager += OpenOrFocusIconManagerWindow;
        EmbeddedObjectEditor.ObjectDataChanged += OnObjectEditorDataChanged;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Activated += (_, _) => Map3DViewport?.SetRenderPaused(false);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var totalSw = Stopwatch.StartNew();
        _settings = WorkspaceSettings.Load();
        ApplySavedWorkspacePreferences();
        Show();
        Activate();
        LocalizationService.SetLanguage(_settings.AppLanguage, notify: false);
        LocalizationService.LanguageChanged += OnAppLanguageChanged;
        WorkspaceSettings.AdvancedViewSettingsChanged += OnAdvancedViewSettingsChanged;
        ApplyMainWindowLocalization();
        RefreshRecentMapsMenu();

        if (MenuWindowedMode != null)
            MenuWindowedMode.IsChecked = _settings.WindowedMode;
        if (MenuModulesSeparateWindows != null)
            MenuModulesSeparateWindows.IsChecked = _settings.OpenModulesInSeparateWindows;

        await InitializeBaseMpqAsync();

        // Arranque Limpio: No auto-cargar ningún mapa (solicitud explícita del usuario)
        _currentProject = null;
        _isMapCompiledAndReady = false;
        UpdateTestButtonState();
        EmbeddedObjectEditor.LoadProject(null);
        MapViewport.LoadProject(null);
        Map3DViewport.LoadMap(null);
        ImgSidebarMinimap.Source = null;
        Title = "Warcraft III World Editor (1.27b)";
        TxtStatusBarLeft.Text = string.Empty;

        // Pre-warm WebView2 3D engine while TabMapViewport is visible so loading a map never stalls at 74%
        if (TabMapViewport != null)
            TabMapViewport.IsSelected = true;
        _ = Map3DViewport.EnsureEngineInitializedAsync();

        totalSw.Stop();
        try
        {
            var statusReport =
                $"Status: OK\n" +
                $"TotalLoadMs: {totalSw.ElapsedMilliseconds}\n" +
                $"BaseSlkObjects: {_baseDataService.LoadedBaseObjectsCount}\n" +
                $"MapLoaded: {_currentProject?.FileName ?? "None"}\n" +
                $"PlacedUnits: {_currentProject?.PlacedUnits.Count ?? 0}\n" +
                $"PlacedDoodads: {_currentProject?.PlacedDoodads.Count ?? 0}\n" +
                $"Regions: {_currentProject?.Regions.Count ?? 0}\n" +
                $"CustomObjects: {_currentProject?.Objects.Count ?? 0}\n" +
                $"Triggers: {_currentProject?.TriggerTree.Sum(c => c.Children.Count) ?? 0}\n";
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup_status.log"), statusReport);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow.Startup", "Could not write startup_status.log.", ex);
        }
    }

    private async Task InitializeBaseMpqAsync()
    {
        TxtStatusBarRight.Text = string.Empty;
        _blpIconService.ConfigureBaseMpqs(_settings);
        await Task.Run(() => _baseDataService.LoadFromWarcraftFolder(_settings));
        TxtStatusBarRight.Text = string.Empty;
    }

    private async Task LoadMapFileAsync(string filePath)
    {
        MapProgressWindow? progressWin = null;
        try
        {
            var sw = Stopwatch.StartNew();
            var mapTitle = Path.GetFileName(filePath);
            TxtStatusBarLeft.Text = $"Cargando mapa: {mapTitle}...";

            if (IsLoaded && IsVisible)
            {
                progressWin = new MapProgressWindow("World Editor — Cargando Mapa...", mapTitle, "Abriendo archivo MPQ...")
                {
                    Owner = this
                };
                progressWin.Show();
                progressWin.UpdateProgress(2, "Abriendo archivo MPQ...");
                await Task.Yield();
            }

            var project = await Task.Run(() => _mapMpqService.LoadMap(filePath, (pct, msg) =>
            {
                progressWin?.UpdateProgress(pct, msg);
            }));
            sw.Stop();

            _currentProject = project;
            _settings.LastOpenedMapPath = filePath;
            _settings.AddRecentMap(filePath);
            _settings.Save();
            RefreshRecentMapsMenu();

            Title = $"Warcraft III World Editor — [{project.FileName} - {StripColorCodes(project.MapName)}] (1.27b)";

            progressWin?.UpdateProgress(74, "Construyendo minimapa, paleta de herramientas y módulos...");

            // Switch straight to the Terrain Editor BEFORE initializing WebView2 so WvMap has a visible HWND
            if (TabMapViewport != null)
                TabMapViewport.IsSelected = true;
            if (FloatingToolPalette != null)
                FloatingToolPalette.Visibility = _settings.ShowToolPalette ? Visibility.Visible : Visibility.Collapsed;
            UpdateLayout();
            await Task.Yield();

            // Load Map Viewport & Minimap
            MapViewport.LoadProject(project);
            ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
            Map3DViewport.SetContext(_blpIconService, project);
            var presetIdx = Array.FindIndex(LightingPresets, p => string.Equals(p, _settings.LightingPreset, StringComparison.OrdinalIgnoreCase));
            _lightingPresetIndex = presetIdx >= 0 ? presetIdx : 1;
            UpdateSidebarLightingLabel();
            Map3DViewport.SetLightingPreset(LightingPresets[_lightingPresetIndex]);
            _skyPresetIndex = 0;
            UpdateSidebarSkyLabel();
            Map3DViewport.SetSkyModel(SkyPresets[_skyPresetIndex].Key);
            UpdateMapHeaderOverlay();

            // Populate Tool Palette, Triggers, Object Editor (F6), Imports, Variables
            _mainCodeIde.SetContext(project, _settings);
            RefreshToolPaletteList();
            if (FloatingToolPalette != null)
                FloatingToolPalette.Visibility = _settings.ShowToolPalette ? Visibility.Visible : Visibility.Collapsed;
            TreeTriggers.ItemsSource = project.TriggerTree;
            EmbeddedObjectEditor.LoadProject(project);
            _embeddedTriggerEditorWindow?.LoadProject(project);
            _embeddedIconManagerWindow?.SetProject(project);
            _embeddedOptimizerWindow?.SetProject(project);
            _embeddedMapMediaWindow?.SetProject(project, MapViewport.MinimapBitmap);
            _embeddedSoundEditorWindow?.SetProject(project);
            _embeddedAiEditorWindow?.SetProject(project);
            if (_standaloneObjectEditorWindow != null && _standaloneObjectEditorWindow.IsLoaded)
            {
                _standaloneObjectEditorWindow.LoadProject(project);
            }
            if (_standaloneTriggerEditorWindow != null && _standaloneTriggerEditorWindow.IsLoaded)
            {
                _standaloneTriggerEditorWindow.LoadProject(project);
            }
            if (_standaloneIconManagerWindow != null && _standaloneIconManagerWindow.IsLoaded)
            {
                _standaloneIconManagerWindow.SetProject(project);
            }
            if (_standaloneOptimizerWindow != null && _standaloneOptimizerWindow.IsLoaded)
            {
                _standaloneOptimizerWindow.SetProject(project);
            }
            if (_standaloneMapMediaWindow != null && _standaloneMapMediaWindow.IsLoaded)
            {
                _standaloneMapMediaWindow.SetProject(project, MapViewport.MinimapBitmap);
            }
            if (_standaloneSoundEditorWindow != null && _standaloneSoundEditorWindow.IsLoaded)
            {
                _standaloneSoundEditorWindow.SetProject(project);
            }
            if (_standaloneAiEditorWindow != null && _standaloneAiEditorWindow.IsLoaded)
            {
                _standaloneAiEditorWindow.SetProject(project);
            }
            RefreshImportsGrid();
            RefreshGlobalVariablesGrid();

            var firstNode = project.TriggerTree.FirstOrDefault();
            if (firstNode != null)
                SelectTriggerNode(firstNode);

            // Start in Official World Editor Gameplay Camera View (Distance 1650)
            MapViewport.ResetCameraToStandardEditorView();

            await Map3DViewport.LoadMapAsync(project, (pct, msg) =>
            {
                progressWin?.UpdateProgress(pct, msg);
            });

            progressWin?.UpdateProgress(100, "Mapa cargado con éxito.");
            progressWin?.Close();
            progressWin = null;

            _terrainStrokeSnapshot = null;
            _undoService.Clear();
            Sync3DLayersAndRegions();
            _diagnostics.Clear();
            _diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Info",
                Line = 1,
                Source = "World Editor 1.27b",
                TriggerOrFile = project.FileName,
                Message = $"Mapa cargado en {sw.Elapsed.TotalSeconds:F2}s — Terreno {project.Terrain.GridWidth - 1}x{project.Terrain.GridHeight - 1}, {project.PlacedUnits.Count} unidades, {project.PlacedDoodads.Count:N0} doodads, {project.Regions.Count} regiones, {project.GlobalVariables.Count:N0} variables globales y {project.Objects.Count:N0} objetos personalizados."
            });

            if (project.LoadWarnings.Count > 0)
            {
                AppLogger.Warn("MainWindow.LoadMap", $"Map '{project.FileName}' loaded with {project.LoadWarnings.Count} warning(s).");
                foreach (var w in project.LoadWarnings)
                {
                    _diagnostics.Add(new CompilerDiagnostic
                    {
                        Severity = "Warning",
                        Line = 1,
                        Source = "MPQ Loader",
                        TriggerOrFile = project.FileName,
                        Message = w
                    });
                }
                TxtStatusBarRight.Text = $"⚠ {project.LoadWarnings.Count} aviso(s) al cargar (ver log/diagnósticos)";
            }

            TxtStatusBarLeft.Text = $"{project.FileName}  |  Terreno: {project.Terrain.GridWidth - 1}x{project.Terrain.GridHeight - 1} ({project.Terrain.TilesetName})  |  Unidades: {project.PlacedUnits.Count}  |  Doodads: {project.PlacedDoodads.Count:N0}  |  Regiones: {project.Regions.Count}";
            _isMapCompiledAndReady = false;
            UpdateTestButtonState();
        }
        catch (Exception ex)
        {
            AppLogger.Error("MainWindow.LoadMap", $"Failed to load map '{filePath}'", ex);
            progressWin?.Close();
            progressWin = null;
            MessageBox.Show(this, $"Error al abrir el mapa:\n{ex.Message}", "Error MPQ", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            progressWin?.Close();
        }
    }

    private ObjectEditorWindow? _standaloneObjectEditorWindow;
    private TriggerEditorWindow? _standaloneTriggerEditorWindow;
    private IconManagerWindow? _standaloneIconManagerWindow;
    private OptimizerWindow? _standaloneOptimizerWindow;
    private MapMediaManagerWindow? _standaloneMapMediaWindow;
    private SoundEditorWindow? _standaloneSoundEditorWindow;
    private AiEditorWindow? _standaloneAiEditorWindow;
    private CampaignEditorWindow? _standaloneCampaignEditorWindow;
    private Window? _standaloneImportsWindow;
    private Window? _standaloneGlobalSearchWindow;

    private TriggerEditorWindow? _embeddedTriggerEditorWindow;
    private UIElement? _embeddedTriggerEditorContent;
    private IconManagerWindow? _embeddedIconManagerWindow;
    private UIElement? _embeddedIconManagerContent;
    private OptimizerWindow? _embeddedOptimizerWindow;
    private UIElement? _embeddedOptimizerContent;
    private MapMediaManagerWindow? _embeddedMapMediaWindow;
    private UIElement? _embeddedMapMediaContent;
    private SoundEditorWindow? _embeddedSoundEditorWindow;
    private UIElement? _embeddedSoundEditorContent;
    private AiEditorWindow? _embeddedAiEditorWindow;
    private UIElement? _embeddedAiEditorContent;
    private CampaignEditorWindow? _embeddedCampaignEditorWindow;
    private UIElement? _embeddedCampaignEditorContent;

    private object? _importsTabOriginalContent;
    private object? _globalSearchTabOriginalContent;

    private void ReturnToMapViewport()
    {
        if (TabMapViewport != null)
            TabMapViewport.IsSelected = true;
    }

    private void ShowEmbeddedModuleControl(UIElement? content)
    {
        if (EmbeddedModuleHost == null || TabEmbeddedModule == null)
            return;

        if (!ReferenceEquals(EmbeddedModuleHost.Content, content))
            EmbeddedModuleHost.Content = content;

        TabEmbeddedModule.IsSelected = true;
    }

    private static UIElement? DetachWindowContent(Window win)
    {
        var content = win.Content as UIElement;
        win.Content = null;
        return content;
    }

    private Window CreateHostedTabWindow(string title, object? content, Action onRestoring)
    {
        var win = new Window
        {
            Title = title,
            Width = 1120,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = Background,
            Content = content
        };

        win.Closed += (_, _) =>
        {
            win.Content = null;
            onRestoring();
        };

        return win;
    }

    private void ResetModuleHostsForModeChange()
    {
        if (_settings.OpenModulesInSeparateWindows)
        {
            if (EmbeddedModuleHost != null)
                EmbeddedModuleHost.Content = null;
            ReturnToMapViewport();
            return;
        }

        SafeCloseChildWindow(_standaloneImportsWindow, nameof(_standaloneImportsWindow));
        SafeCloseChildWindow(_standaloneGlobalSearchWindow, nameof(_standaloneGlobalSearchWindow));
        SafeCloseChildWindow(_standaloneObjectEditorWindow, nameof(_standaloneObjectEditorWindow));
        SafeCloseChildWindow(_standaloneTriggerEditorWindow, nameof(_standaloneTriggerEditorWindow));
        SafeCloseChildWindow(_standaloneIconManagerWindow, nameof(_standaloneIconManagerWindow));
        SafeCloseChildWindow(_standaloneOptimizerWindow, nameof(_standaloneOptimizerWindow));
        SafeCloseChildWindow(_standaloneMapMediaWindow, nameof(_standaloneMapMediaWindow));
        SafeCloseChildWindow(_standaloneSoundEditorWindow, nameof(_standaloneSoundEditorWindow));
        SafeCloseChildWindow(_standaloneAiEditorWindow, nameof(_standaloneAiEditorWindow));
        SafeCloseChildWindow(_standaloneCampaignEditorWindow, nameof(_standaloneCampaignEditorWindow));
    }

    private static void SafeCloseChildWindow(Window? win, string name)
    {
        if (win == null) return;
        try { win.Close(); }
        catch (Exception ex) { AppLogger.Warn("MainWindow.ChildWindow", $"Error closing '{name}'.", ex); }
    }

    private void OpenOrFocusObjectEditorWindow(W3ObjectCategory cat = W3ObjectCategory.Units, string? rawcode = null)
    {
        if (!_settings.OpenModulesInSeparateWindows)
        {
            EmbeddedObjectEditor.SelectCategoryAndSearch(cat, rawcode);
            if (TabObjects != null)
                TabObjects.IsSelected = true;
            return;
        }

        if (_standaloneObjectEditorWindow == null || !_standaloneObjectEditorWindow.IsLoaded)
        {
            _standaloneObjectEditorWindow = new ObjectEditorWindow(_baseDataService, _blpIconService, _currentProject, cat, rawcode)
            {
                Owner = this
            };
            _standaloneObjectEditorWindow.RequestOpenIconManager += OpenOrFocusIconManagerWindow;
            _standaloneObjectEditorWindow.ObjectDataChanged += OnObjectEditorDataChanged;
            _standaloneObjectEditorWindow.Activated += (_, _) => Map3DViewport?.SetRenderPaused(true);
            _standaloneObjectEditorWindow.Deactivated += (_, _) =>
            {
                if (IsActive) Map3DViewport?.SetRenderPaused(false);
            };
            _standaloneObjectEditorWindow.Closed += (_, _) =>
            {
                _standaloneObjectEditorWindow = null;
                Map3DViewport?.SetRenderPaused(false);
            };
            Map3DViewport?.SetRenderPaused(true);
            _standaloneObjectEditorWindow.Show();
        }
        else
        {
            if (_standaloneObjectEditorWindow.WindowState == WindowState.Minimized)
                _standaloneObjectEditorWindow.WindowState = WindowState.Normal;
            Map3DViewport?.SetRenderPaused(true);
            _standaloneObjectEditorWindow.Activate();
            _standaloneObjectEditorWindow.Focus();
            _standaloneObjectEditorWindow.SelectCategoryAndSearch(cat, rawcode);
        }
    }

    private void OpenOrFocusTriggerEditorWindow(TriggerNode? initialNode = null)
    {
        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedTriggerEditorWindow == null || _embeddedTriggerEditorContent == null)
            {
                _embeddedTriggerEditorWindow = new TriggerEditorWindow(_compilerService, _settings, _currentProject, initialNode)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedTriggerEditorWindow.RequestOpenObjectEditor += () => OpenOrFocusObjectEditorWindow();
                _embeddedTriggerEditorWindow.RequestSaveAndCompile += () => SaveAndCompileMapAsync(forceFullCompile: true);
                _embeddedTriggerEditorContent = DetachWindowContent(_embeddedTriggerEditorWindow);
            }
            else
            {
                _embeddedTriggerEditorWindow.LoadProject(_currentProject);
                if (initialNode != null)
                    _embeddedTriggerEditorWindow.SelectTriggerNode(initialNode);
            }

            ShowEmbeddedModuleControl(_embeddedTriggerEditorContent);
            return;
        }

        if (_standaloneTriggerEditorWindow == null || !_standaloneTriggerEditorWindow.IsLoaded)
        {
            _standaloneTriggerEditorWindow = new TriggerEditorWindow(_compilerService, _settings, _currentProject, initialNode)
            {
                Owner = this
            };
            _standaloneTriggerEditorWindow.RequestOpenObjectEditor += () => OpenOrFocusObjectEditorWindow();
            _standaloneTriggerEditorWindow.RequestSaveAndCompile += () => SaveAndCompileMapAsync(forceFullCompile: true);
            _standaloneTriggerEditorWindow.Closed += (_, _) => _standaloneTriggerEditorWindow = null;
            _standaloneTriggerEditorWindow.Show();
        }
        else
        {
            if (_standaloneTriggerEditorWindow.WindowState == WindowState.Minimized)
                _standaloneTriggerEditorWindow.WindowState = WindowState.Normal;
            _standaloneTriggerEditorWindow.Activate();
            _standaloneTriggerEditorWindow.Focus();
            if (initialNode != null)
                _standaloneTriggerEditorWindow.SelectTriggerNode(initialNode);
        }
    }

    private void OpenStandaloneObjectEditorWindow()
    {
        OpenOrFocusObjectEditorWindow();
    }

    private void OnObjectEditorDataChanged(W3ObjectEntry? changedEntry)
    {
        if (_currentProject != null)
        {
            foreach (var u in _currentProject.PlacedUnits)
            {
                if (u.Rawcode == "sloc") continue;
                u.IsBuilding = PathingService.IsUnitBuilding(u.Rawcode, _currentProject, _baseDataService);
                if (changedEntry != null && u.Rawcode.Equals(changedEntry.Rawcode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(changedEntry.Name))
                {
                    u.Name = StripColorCodes(changedEntry.Name);
                }
            }
            if (changedEntry != null)
            {
                foreach (var d in _currentProject.PlacedDoodads)
                {
                    if (d.Rawcode.Equals(changedEntry.Rawcode, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(changedEntry.Name))
                    {
                        d.Name = StripColorCodes(changedEntry.Name);
                    }
                }
            }
        }
        Sync3DPathingMetadata();
        MapViewport?.MarkViewportDirty();
        if (ImgSidebarMinimap != null && MapViewport != null)
        {
            ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
        }
        RefreshToolPaletteList();
        UpdateTestButtonState();
    }

    private void BtnOpenIconManager_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusIconManagerWindow(null);
    }

    private void OpenOrFocusIconManagerWindow(string? initialIconPath = null)
    {
        Action<string> onIconImported = savedMpqPath =>
        {
            RefreshImportsGrid();
            UpdateTestButtonState();
            TxtStatusBarLeft.Text = $"Icono custom agregado a Importaciones: {savedMpqPath} (con DISBTN automático)";
        };

        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedIconManagerWindow == null || _embeddedIconManagerContent == null)
            {
                _embeddedIconManagerWindow = new IconManagerWindow(_blpIconService, _currentProject, onIconImported, _baseDataService)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedIconManagerContent = DetachWindowContent(_embeddedIconManagerWindow);
            }
            else
            {
                _embeddedIconManagerWindow.SetProject(_currentProject);
            }

            if (!string.IsNullOrWhiteSpace(initialIconPath))
                _embeddedIconManagerWindow.LoadIconByMpqPath(initialIconPath);

            ShowEmbeddedModuleControl(_embeddedIconManagerContent);
            return;
        }

        if (_standaloneIconManagerWindow == null || !_standaloneIconManagerWindow.IsLoaded)
        {
            _standaloneIconManagerWindow = new IconManagerWindow(_blpIconService, _currentProject, onIconImported, _baseDataService)
            {
                Owner = this
            };
            _standaloneIconManagerWindow.Closed += (_, _) => _standaloneIconManagerWindow = null;
            _standaloneIconManagerWindow.Show();
        }
        else
        {
            if (_standaloneIconManagerWindow.WindowState == WindowState.Minimized)
                _standaloneIconManagerWindow.WindowState = WindowState.Normal;
            _standaloneIconManagerWindow.SetProject(_currentProject);
            _standaloneIconManagerWindow.Activate();
            _standaloneIconManagerWindow.Focus();
        }

        if (!string.IsNullOrWhiteSpace(initialIconPath))
        {
            _standaloneIconManagerWindow.LoadIconByMpqPath(initialIconPath);
        }
    }

    private void BtnOpenOptimizer_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusOptimizerWindow();
    }

    private void BtnOpenSoundEditor_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusSoundEditorWindow();
    }

    private void BtnOpenAiEditor_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusAiEditorWindow();
    }

    private void BtnOpenCampaignEditor_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusCampaignEditorWindow();
    }

    public void OpenOrFocusSoundEditorWindow()
    {
        Action onSoundsChanged = () =>
        {
            RefreshImportsGrid();
            UpdateTestButtonState();
        };

        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedSoundEditorWindow == null || _embeddedSoundEditorContent == null)
            {
                _embeddedSoundEditorWindow = new SoundEditorWindow(_settings, _currentProject)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedSoundEditorWindow.SoundsUpdated += onSoundsChanged;
                _embeddedSoundEditorContent = DetachWindowContent(_embeddedSoundEditorWindow);
            }
            else
            {
                _embeddedSoundEditorWindow.SetProject(_currentProject);
            }
            ShowEmbeddedModuleControl(_embeddedSoundEditorContent);
            return;
        }

        if (_standaloneSoundEditorWindow == null || !_standaloneSoundEditorWindow.IsLoaded)
        {
            _standaloneSoundEditorWindow = new SoundEditorWindow(_settings, _currentProject) { Owner = this };
            _standaloneSoundEditorWindow.SoundsUpdated += onSoundsChanged;
            _standaloneSoundEditorWindow.Closed += (_, _) => _standaloneSoundEditorWindow = null;
            _standaloneSoundEditorWindow.Show();
        }
        else
        {
            if (_standaloneSoundEditorWindow.WindowState == WindowState.Minimized)
                _standaloneSoundEditorWindow.WindowState = WindowState.Normal;
            _standaloneSoundEditorWindow.SetProject(_currentProject);
            _standaloneSoundEditorWindow.Activate();
            _standaloneSoundEditorWindow.Focus();
        }
    }

    public void OpenOrFocusAiEditorWindow()
    {
        Action onAiChanged = () =>
        {
            RefreshImportsGrid();
            UpdateTestButtonState();
        };

        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedAiEditorWindow == null || _embeddedAiEditorContent == null)
            {
                _embeddedAiEditorWindow = new AiEditorWindow(_currentProject, _baseDataService)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedAiEditorWindow.AiProjectUpdated += onAiChanged;
                _embeddedAiEditorContent = DetachWindowContent(_embeddedAiEditorWindow);
            }
            else
            {
                _embeddedAiEditorWindow.SetProject(_currentProject);
            }
            ShowEmbeddedModuleControl(_embeddedAiEditorContent);
            return;
        }

        if (_standaloneAiEditorWindow == null || !_standaloneAiEditorWindow.IsLoaded)
        {
            _standaloneAiEditorWindow = new AiEditorWindow(_currentProject, _baseDataService) { Owner = this };
            _standaloneAiEditorWindow.AiProjectUpdated += onAiChanged;
            _standaloneAiEditorWindow.Closed += (_, _) => _standaloneAiEditorWindow = null;
            _standaloneAiEditorWindow.Show();
        }
        else
        {
            if (_standaloneAiEditorWindow.WindowState == WindowState.Minimized)
                _standaloneAiEditorWindow.WindowState = WindowState.Normal;
            _standaloneAiEditorWindow.SetProject(_currentProject);
            _standaloneAiEditorWindow.Activate();
            _standaloneAiEditorWindow.Focus();
        }
    }

    public void OpenOrFocusCampaignEditorWindow()
    {
        Func<string, Task> openMapCallback = async mapPath =>
        {
            if (!await PromptSaveIfModifiedAsync("antes de abrir el mapa de campaña"))
                return;
            await LoadMapFileAsync(mapPath);
        };

        Func<Task<string?>> saveActiveCallback = async () =>
        {
            if (_currentProject == null) return null;
            bool ok = await SaveAndCompileMapAsync(forceFullCompile: true);
            return ok ? _currentProject.FilePath : null;
        };

        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedCampaignEditorWindow == null || _embeddedCampaignEditorContent == null)
            {
                _embeddedCampaignEditorWindow = new CampaignEditorWindow(_settings, openMapCallback, saveActiveCallback)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedCampaignEditorContent = DetachWindowContent(_embeddedCampaignEditorWindow);
            }
            ShowEmbeddedModuleControl(_embeddedCampaignEditorContent);
            return;
        }

        if (_standaloneCampaignEditorWindow == null || !_standaloneCampaignEditorWindow.IsLoaded)
        {
            _standaloneCampaignEditorWindow = new CampaignEditorWindow(_settings, openMapCallback, saveActiveCallback)
            {
                Owner = this
            };
            _standaloneCampaignEditorWindow.Closed += (_, _) => _standaloneCampaignEditorWindow = null;
            _standaloneCampaignEditorWindow.Show();
        }
        else
        {
            if (_standaloneCampaignEditorWindow.WindowState == WindowState.Minimized)
                _standaloneCampaignEditorWindow.WindowState = WindowState.Normal;
            _standaloneCampaignEditorWindow.Activate();
            _standaloneCampaignEditorWindow.Focus();
        }
    }

    private void BtnOpenMapMedia_Click(object sender, RoutedEventArgs e)
    {
        OpenOrFocusMapMediaWindow(0);
    }

    public void OpenOrFocusMapMediaWindow(int initialTabIndex = 0)
    {
        Action<string> onMediaApplied = summaryMsg =>
        {
            RefreshImportsGrid();
            UpdateTestButtonState();
            TxtStatusBarLeft.Text = summaryMsg;
        };

        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedMapMediaWindow == null || _embeddedMapMediaContent == null)
            {
                _embeddedMapMediaWindow = new MapMediaManagerWindow(
                    _blpIconService,
                    _currentProject,
                    MapViewport?.MinimapBitmap,
                    onMediaApplied,
                    initialTabIndex)
                {
                    EmbeddedCloseHandler = ReturnToMapViewport
                };
                _embeddedMapMediaContent = DetachWindowContent(_embeddedMapMediaWindow);
            }
            else
            {
                _embeddedMapMediaWindow.SetProject(_currentProject, MapViewport?.MinimapBitmap);
                _embeddedMapMediaWindow.SelectTab(initialTabIndex);
            }

            ShowEmbeddedModuleControl(_embeddedMapMediaContent);
            return;
        }

        if (_standaloneMapMediaWindow == null || !_standaloneMapMediaWindow.IsLoaded)
        {
            _standaloneMapMediaWindow = new MapMediaManagerWindow(
                _blpIconService,
                _currentProject,
                MapViewport?.MinimapBitmap,
                onMediaApplied,
                initialTabIndex)
            {
                Owner = this
            };
            _standaloneMapMediaWindow.Closed += (_, _) => _standaloneMapMediaWindow = null;
            _standaloneMapMediaWindow.Show();
        }
        else
        {
            if (_standaloneMapMediaWindow.WindowState == WindowState.Minimized)
                _standaloneMapMediaWindow.WindowState = WindowState.Normal;
            _standaloneMapMediaWindow.SetProject(_currentProject, MapViewport?.MinimapBitmap);
            _standaloneMapMediaWindow.SelectTab(initialTabIndex);
            _standaloneMapMediaWindow.Activate();
            _standaloneMapMediaWindow.Focus();
        }
    }

    private void OpenOrFocusOptimizerWindow()
    {
        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_embeddedOptimizerWindow == null || _embeddedOptimizerContent == null)
            {
                _embeddedOptimizerWindow = new OptimizerWindow(_settings, _currentProject);
                _embeddedOptimizerContent = DetachWindowContent(_embeddedOptimizerWindow);
            }
            else
            {
                _embeddedOptimizerWindow.SetProject(_currentProject);
            }

            ShowEmbeddedModuleControl(_embeddedOptimizerContent);
            return;
        }

        if (_standaloneOptimizerWindow == null || !_standaloneOptimizerWindow.IsLoaded)
        {
            _standaloneOptimizerWindow = new OptimizerWindow(_settings, _currentProject)
            {
                Owner = this
            };
            _standaloneOptimizerWindow.Closed += (_, _) => _standaloneOptimizerWindow = null;
            _standaloneOptimizerWindow.Show();
        }
        else
        {
            if (_standaloneOptimizerWindow.WindowState == WindowState.Minimized)
                _standaloneOptimizerWindow.WindowState = WindowState.Normal;
            _standaloneOptimizerWindow.SetProject(_currentProject);
            _standaloneOptimizerWindow.Activate();
            _standaloneOptimizerWindow.Focus();
        }
    }

    private void OpenOrFocusImportsModule()
    {
        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_standaloneImportsWindow != null)
            {
                SafeCloseChildWindow(_standaloneImportsWindow, nameof(_standaloneImportsWindow));
            }
            if (TabImports != null)
            {
                if (TabImports.Content == null && _importsTabOriginalContent != null)
                    TabImports.Content = _importsTabOriginalContent;
                TabImports.IsSelected = true;
            }
            return;
        }

        if (_standaloneImportsWindow == null || !_standaloneImportsWindow.IsLoaded)
        {
            if (TabImports == null)
                return;

            _importsTabOriginalContent ??= TabImports.Content;
            TabImports.Content = null;

            _standaloneImportsWindow = CreateHostedTabWindow(
                LocalizationService.L("Gestor de Importaciones (F12)", "Import Manager (F12)"),
                _importsTabOriginalContent,
                () =>
                {
                    if (TabImports != null && _importsTabOriginalContent != null)
                        TabImports.Content = _importsTabOriginalContent;
                    _standaloneImportsWindow = null;
                });
            _standaloneImportsWindow.Show();
        }
        else
        {
            if (_standaloneImportsWindow.WindowState == WindowState.Minimized)
                _standaloneImportsWindow.WindowState = WindowState.Normal;
            _standaloneImportsWindow.Activate();
            _standaloneImportsWindow.Focus();
        }
    }

    private void OpenOrFocusGlobalSearchModule(bool focusQuery = true)
    {
        if (!_settings.OpenModulesInSeparateWindows)
        {
            if (_standaloneGlobalSearchWindow != null)
            {
                SafeCloseChildWindow(_standaloneGlobalSearchWindow, nameof(_standaloneGlobalSearchWindow));
            }
            if (TabGlobalSearch != null)
            {
                if (TabGlobalSearch.Content == null && _globalSearchTabOriginalContent != null)
                    TabGlobalSearch.Content = _globalSearchTabOriginalContent;
                TabGlobalSearch.IsSelected = true;
            }
            if (focusQuery)
                TxtGlobalSearchQuery?.Focus();
            return;
        }

        if (_standaloneGlobalSearchWindow == null || !_standaloneGlobalSearchWindow.IsLoaded)
        {
            if (TabGlobalSearch == null)
                return;

            _globalSearchTabOriginalContent ??= TabGlobalSearch.Content;
            TabGlobalSearch.Content = null;

            _standaloneGlobalSearchWindow = CreateHostedTabWindow(
                LocalizationService.L("Variables & Buscador Global", "Variables & Global Search"),
                _globalSearchTabOriginalContent,
                () =>
                {
                    if (TabGlobalSearch != null && _globalSearchTabOriginalContent != null)
                        TabGlobalSearch.Content = _globalSearchTabOriginalContent;
                    _standaloneGlobalSearchWindow = null;
                });
            _standaloneGlobalSearchWindow.Show();
            if (focusQuery)
                TxtGlobalSearchQuery?.Focus();
        }
        else
        {
            if (_standaloneGlobalSearchWindow.WindowState == WindowState.Minimized)
                _standaloneGlobalSearchWindow.WindowState = WindowState.Normal;
            _standaloneGlobalSearchWindow.Activate();
            _standaloneGlobalSearchWindow.Focus();
            if (focusQuery)
                TxtGlobalSearchQuery?.Focus();
        }
    }

    // ==================== MAP VIEWPORT, MINIMAP & FLOATING TOOL PALETTE ====================

    private float _lastCursorWx;
    private float _lastCursorWy;
    private float _lastCursorWz;
    private bool _hasLastCursorPos;

    private void MapViewport_CursorMovedOnMap(float wx, float wy, float wz, int cliff)
    {
        _lastCursorWx = wx;
        _lastCursorWy = wy;
        _lastCursorWz = wz;
        _hasLastCursorPos = true;
        TxtStatusCoords.Text = $"Point: ({wx:F0}, {wy:F0}, {wz:F0})  |  Cliff: {cliff}";
    }

    private void Map3DViewport_CursorMoved(float wx, float wy, float wz)
    {
        _lastCursorWx = wx;
        _lastCursorWy = wy;
        _lastCursorWz = wz;
        _hasLastCursorPos = true;
        TxtStatusCoords.Text = $"Point: ({wx:F0}, {wy:F0}, {wz:F0})";
    }

    private void CopyCoordinatesToClipboard(float wx, float wy, float wz, bool includeZ)
    {
        _lastCursorWx = wx;
        _lastCursorWy = wy;
        _lastCursorWz = wz;
        _hasLastCursorPos = true;

        var text = includeZ
            ? string.Format(CultureInfo.InvariantCulture, "{0:F1}, {1:F1}, {2:F1}", wx, wy, wz)
            : string.Format(CultureInfo.InvariantCulture, "{0:F1}, {1:F1}", wx, wy);

        try
        {
            Clipboard.SetText(text);
            TxtStatusBarLeft.Text = includeZ
                ? $"📋 Coordenadas (X, Y, Z) copiadas: {text}"
                : $"📋 Coordenadas (X, Y) copiadas: {text}  (mantén Alt para incluir altura Z)";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow.CopyCoords", "Clipboard copy failed.", ex);
        }
    }

    private void MapViewport_SelectionChanged(object? entity)
    {
        switch (entity)
        {
            case W3PlacedUnit u:
                TxtSelectedMapEntityTitle.Text = $"[{u.Rawcode}] {u.Name}";
                TxtSelectedMapEntityVar.Text = $"JASS: {u.JassVariableName}";
                TxtSelectedMapEntityPos.Text = $"Pos: ({u.X:F0}, {u.Y:F0}, {u.Z:F0})";
                TxtSelectedMapEntityOwner.Text = $"Dueño: {u.PlayerName}";
                TxtStatusSelected.Text = $"Selected: [{u.Rawcode}] {u.Name} ({u.JassVariableName})";
                break;

            case W3MapRegion r:
                TxtSelectedMapEntityTitle.Text = $"[Región #{r.CreationNumber}] {r.Name}";
                TxtSelectedMapEntityVar.Text = $"JASS: {r.JassVariableName}";
                TxtSelectedMapEntityPos.Text = $"Centro: ({r.CenterX:F0}, {r.CenterY:F0}) • Tam: {r.Width:F0}x{r.Height:F0}";
                TxtSelectedMapEntityOwner.Text = "Tipo: Rect / Región del Mapa";
                TxtStatusSelected.Text = $"Selected: Región '{r.Name}' ({r.JassVariableName})";
                break;

            case W3PlacedDoodad d:
                TxtSelectedMapEntityTitle.Text = $"[{d.Rawcode}] Doodad / Árbol #{d.CreationNumber}";
                TxtSelectedMapEntityVar.Text = $"Rawcode: '{d.Rawcode}' (Escala: {d.Scale:F2})";
                TxtSelectedMapEntityPos.Text = $"Pos: ({d.X:F0}, {d.Y:F0}, {d.Z:F0})";
                TxtSelectedMapEntityOwner.Text = $"Vida: {d.Life}%";
                TxtStatusSelected.Text = $"Selected: Doodad [{d.Rawcode}] #{d.CreationNumber}";
                break;

            default:
                TxtSelectedMapEntityTitle.Text = "Ninguno";
                TxtSelectedMapEntityVar.Text = "Var: -";
                TxtSelectedMapEntityPos.Text = "Pos: -";
                TxtSelectedMapEntityOwner.Text = "Dueño: -";
                TxtStatusSelected.Text = "Selected: Ninguno";
                break;
        }
        PopulateSelectedEntityEditor(entity);
    }

    private float _current3DCameraDistance = 1650f;
    private float _current3DCameraAngleDeg = 90f;
    private float _last3DTargetX;
    private float _last3DTargetY;
    private float[] _last3DFrustumCorners = Array.Empty<float>();

    private void MapViewport_CameraChanged()
    {
        if (Map3DViewport?.Visibility != Visibility.Visible)
        {
            TxtSidebarDistance.Text = MapViewport.CameraDistance.ToString();
            UpdateMinimapCameraRectangle();
        }
    }

    private void Map3DViewport_CameraViewChanged(float targetX, float targetY, float distance, float angleDeg, float[] corners)
    {
        _current3DCameraDistance = Math.Clamp(distance, 300f, 18000f);
        _current3DCameraAngleDeg = ((angleDeg % 360f) + 360f) % 360f;
        _last3DTargetX = targetX;
        _last3DTargetY = targetY;
        _last3DFrustumCorners = corners ?? Array.Empty<float>();

        if (TxtSidebarDistance != null)
            TxtSidebarDistance.Text = ((int)Math.Round(_current3DCameraDistance)).ToString();
        if (TxtSidebarRotate != null)
            TxtSidebarRotate.Text = ((int)Math.Round(_current3DCameraAngleDeg)).ToString();

        UpdateMinimapCameraFrustumFrom3D(targetX, targetY, _current3DCameraDistance, _last3DFrustumCorners);
    }

    private void UpdateMinimapCameraFrustumFrom3D(float targetX, float targetY, float distance, float[] corners)
    {
        if (_currentProject == null || PolyMinimapCamera == null)
            return;

        var t = _currentProject.Terrain;
        if (t.WorldWidth <= 1 || t.WorldHeight <= 1)
            return;

        double miniW = CanvasMinimapOverlay != null && CanvasMinimapOverlay.ActualWidth > 16 ? CanvasMinimapOverlay.ActualWidth : 198.0;
        double miniH = CanvasMinimapOverlay != null && CanvasMinimapOverlay.ActualHeight > 16 ? CanvasMinimapOverlay.ActualHeight : 198.0;

        Point WorldToMini(double wx, double wy)
        {
            double u = (wx - t.OffsetX) / t.WorldWidth;
            double v = (wy - t.OffsetY) / t.WorldHeight;
            double mx = Math.Clamp(u * miniW, 1.0, miniW - 1.0);
            double my = Math.Clamp((1.0 - v) * miniH, 1.0, miniH - 1.0);
            return new Point(mx, my);
        }

        if (corners is { Length: >= 8 } && corners.Take(8).All(f => float.IsFinite(f)))
        {
            PolyMinimapCamera.Points = new PointCollection
            {
                WorldToMini(corners[0], corners[1]),
                WorldToMini(corners[2], corners[3]),
                WorldToMini(corners[4], corners[5]),
                WorldToMini(corners[6], corners[7])
            };
            return;
        }

        // Fallback trapezoid proportional to camera distance
        double halfBottom = Math.Max(256.0, distance * 0.52);
        double halfTop = Math.Max(360.0, distance * 0.78);
        double depthTop = Math.Max(280.0, distance * 0.62);
        double depthBottom = Math.Max(200.0, distance * 0.42);

        PolyMinimapCamera.Points = new PointCollection
        {
            WorldToMini(targetX - halfTop, targetY + depthTop),
            WorldToMini(targetX + halfTop, targetY + depthTop),
            WorldToMini(targetX + halfBottom, targetY - depthBottom),
            WorldToMini(targetX - halfBottom, targetY - depthBottom)
        };
    }

    private void UpdateMinimapCameraRectangle()
    {
        if (_currentProject == null || PolyMinimapCamera == null)
            return;

        if (_last3DFrustumCorners.Length >= 8)
        {
            UpdateMinimapCameraFrustumFrom3D(_last3DTargetX, _last3DTargetY, _current3DCameraDistance, _last3DFrustumCorners);
            return;
        }

        var t = _currentProject.Terrain;
        var vis = MapViewport.GetVisibleWorldBounds();

        const double miniSize = 198.0;
        var uLeft = (vis.Left - t.OffsetX) / t.WorldWidth;
        var uRight = (vis.Right - t.OffsetX) / t.WorldWidth;
        var vBottom = (vis.Top - t.OffsetY) / t.WorldHeight;
        var vTop = (vis.Bottom - t.OffsetY) / t.WorldHeight;

        var rx = Math.Clamp(uLeft * miniSize, 2, miniSize - 8);
        var ry = Math.Clamp((1.0 - vTop) * miniSize, 2, miniSize - 8);
        var rw = Math.Clamp((uRight - uLeft) * miniSize, 16, miniSize - rx);
        var rh = Math.Clamp((vTop - vBottom) * miniSize, 16, miniSize - ry);

        PolyMinimapCamera.Points = new PointCollection
        {
            new Point(rx, ry),
            new Point(rx + rw, ry),
            new Point(rx + rw * 0.88, ry + rh),
            new Point(rx + rw * 0.12, ry + rh)
        };
    }

    private void MinimapBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is IInputElement el)
        {
            el.CaptureMouse();
            PanCameraFromMinimapPoint(e.GetPosition(ImgSidebarMinimap));
        }
    }

    private void MinimapBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            PanCameraFromMinimapPoint(e.GetPosition(ImgSidebarMinimap));
        }
        else if (sender is UIElement { IsMouseCaptured: true } el)
        {
            el.ReleaseMouseCapture();
        }
    }

    private void MinimapBox_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_currentProject == null) return;
        float factor = e.Delta > 0 ? 0.86f : 1.16f;
        _current3DCameraDistance = Math.Clamp(_current3DCameraDistance * factor, 300f, 18000f);
        Map3DViewport?.SetCameraParams(distance: _current3DCameraDistance);
        e.Handled = true;
    }

    private void PanCameraFromMinimapPoint(Point pt)
    {
        if (_currentProject == null)
            return;

        var t = _currentProject.Terrain;
        double miniW = ImgSidebarMinimap != null && ImgSidebarMinimap.ActualWidth > 16 ? ImgSidebarMinimap.ActualWidth : 198.0;
        double miniH = ImgSidebarMinimap != null && ImgSidebarMinimap.ActualHeight > 16 ? ImgSidebarMinimap.ActualHeight : 198.0;
        var u = Math.Clamp(pt.X / miniW, 0.0, 1.0);
        var v = Math.Clamp(1.0 - (pt.Y / miniH), 0.0, 1.0);
        var wx = t.OffsetX + (u * t.WorldWidth);
        var wy = t.OffsetY + (v * t.WorldHeight);
        MapViewport.CenterOnWorldPoint(wx, wy);
        Map3DViewport?.PanCameraTo((float)wx, (float)wy);
    }

    private void LayerCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        if (MapViewport == null)
            return;

        MapViewport.ShowNeutralBuildingIcons = ChkNeutralBuildings.IsChecked == true;
        MapViewport.ShowCreepCampIcons = ChkCreepCamps.IsChecked == true;
        MapViewport.ShowDoodads = ChkShowDoodads.IsChecked == true;
        MapViewport.ShowRegions = ChkShowRegions.IsChecked == true;
        MapViewport.ShowGrid = ChkShowGrid.IsChecked == true;
        ImgSidebarMinimap.Visibility = ChkViewGameMinimap.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
        ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
        MapViewport.MarkViewportDirty();
        Sync3DLayersAndRegions();
    }

    private void Sync3DLayersAndRegions()
    {
        if (Map3DViewport == null || MapViewport == null)
            return;

        Map3DViewport.SetLayerVisibility(
            MapViewport.ShowUnits,
            ChkShowDoodads?.IsChecked == true,
            ChkShowRegions?.IsChecked == true,
            ChkShowGrid?.IsChecked == true,
            ChkShowPathing?.IsChecked == true,
            ChkShowBounds?.IsChecked == true,
            MenuToggleWeather?.IsChecked != false,
            showCameras: ChkShowCameras?.IsChecked == true,
            gridLevel: ChkShowGrid?.IsChecked == true ? Math.Max(1, _gridLevel) : 0);

        Map3DViewport.SetViewOptions(
            showFog: MenuToggleFog?.IsChecked != false,
            showLighting: MenuToggleLighting?.IsChecked != false,
            showShadows: MenuToggleShadows?.IsChecked != false,
            showWater: MenuToggleWater?.IsChecked != false,
            showSky: MenuToggleSky?.IsChecked != false,
            showPathing: ChkShowPathing?.IsChecked == true,
            terrainMode: _terrainViewMode,
            gridLevel: ChkShowGrid?.IsChecked == true ? Math.Max(1, _gridLevel) : 0,
            lockGameView: MenuLockGameView?.IsChecked == true);

        if (_currentProject != null)
        {
            Map3DViewport.SyncRegions(_currentProject.Regions);
            Map3DViewport.SyncCameras(_currentProject.Cameras);
        }
    }

    private void BtnDistanceDec_Click(object sender, RoutedEventArgs e)
    {
        _current3DCameraDistance = Math.Max(300f, _current3DCameraDistance - 250f);
        MapViewport.CameraDistance = (int)_current3DCameraDistance;
        Map3DViewport?.SetCameraParams(distance: _current3DCameraDistance);
    }

    private void BtnDistanceInc_Click(object sender, RoutedEventArgs e)
    {
        _current3DCameraDistance = Math.Min(18000f, _current3DCameraDistance + 250f);
        MapViewport.CameraDistance = (int)_current3DCameraDistance;
        Map3DViewport?.SetCameraParams(distance: _current3DCameraDistance);
    }

    private void BtnRotateDec_Click(object sender, RoutedEventArgs e)
    {
        _current3DCameraAngleDeg = ((_current3DCameraAngleDeg - 15f) % 360f + 360f) % 360f;
        Map3DViewport?.SetCameraParams(angleDeg: _current3DCameraAngleDeg);
    }

    private void BtnRotateInc_Click(object sender, RoutedEventArgs e)
    {
        _current3DCameraAngleDeg = ((_current3DCameraAngleDeg + 15f) % 360f + 360f) % 360f;
        Map3DViewport?.SetCameraParams(angleDeg: _current3DCameraAngleDeg);
    }

    private void BtnResetMapCamera_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        MapViewport.ResetCameraToFit();
        Map3DViewport.ResetCamera();
    }

    private void BtnStandardEditorCamera_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        MapViewport.ResetCameraToStandardEditorView();
    }

    private void BtnCycleStartLocations_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        MapViewport.CycleStartLocationsOrUnits();
    }

    private void RefreshToolPaletteList()
    {
        if (CmbPaletteMode == null || LstToolPalette == null || PnlTerrainPalette == null)
            return;

        var mode = CmbPaletteMode.SelectedIndex;
        bool isTerrainMode = mode == 3;
        bool isRegionMode = mode == 2;
        bool isCameraMode = mode == 4;
        bool showEntityModeControls = mode == 0 || mode == 1;

        LstToolPalette.Visibility = isTerrainMode ? Visibility.Collapsed : Visibility.Visible;
        PnlTerrainPalette.Visibility = isTerrainMode ? Visibility.Visible : Visibility.Collapsed;
        if (PnlTerrainSizeShape != null)
            PnlTerrainSizeShape.Visibility = isTerrainMode ? Visibility.Visible : Visibility.Collapsed;
        if (PnlUnitDoodadModeControls != null)
            PnlUnitDoodadModeControls.Visibility = showEntityModeControls ? Visibility.Visible : Visibility.Collapsed;
        if (PnlRegionPaletteControls != null)
            PnlRegionPaletteControls.Visibility = isRegionMode ? Visibility.Visible : Visibility.Collapsed;
        if (PnlCameraPaletteControls != null)
            PnlCameraPaletteControls.Visibility = isCameraMode ? Visibility.Visible : Visibility.Collapsed;
        if (CmbPlaceOwner != null)
            CmbPlaceOwner.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (PnlPlaceRandomOptions != null)
            PnlPlaceRandomOptions.Visibility = showEntityModeControls ? Visibility.Visible : Visibility.Collapsed;
        if (ChkPlaceRandomScale != null)
            ChkPlaceRandomScale.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (PnlPlaceVariationRow != null)
            PnlPlaceVariationRow.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (TxtPaletteFilter != null)
            TxtPaletteFilter.Visibility = isTerrainMode ? Visibility.Collapsed : Visibility.Visible;
        if (PnlPaletteActions != null)
            PnlPaletteActions.Visibility = isTerrainMode ? Visibility.Collapsed : Visibility.Visible;

        if (isTerrainMode)
        {
            PopulateTerrainTextureSwatches();
            PopulateTerrainCliffSelector();
            SyncTerrainBrushToViewport();
            return;
        }

        SyncTerrainBrushToViewport();
        CancelPaletteIconHydration();

        bool useUnitIconGrid = mode == 0 && CmbPaletteSource?.SelectedIndex == 1 && _currentProject != null;
        if (PnlUnitCatalogFilters != null)
            PnlUnitCatalogFilters.Visibility = (mode == 0 && CmbPaletteSource?.SelectedIndex == 1) ? Visibility.Visible : Visibility.Collapsed;
        ApplyToolPaletteLayoutMode(useUnitIconGrid);

        if (_currentProject == null)
        {
            LstToolPalette.ItemsSource = null;
            return;
        }

        var q = TxtPaletteFilter?.Text?.Trim() ?? string.Empty;

        if (mode == 0)
        {
            if (CmbPaletteSource?.SelectedIndex == 1)
            {
                var raceFilter = (CmbUnitRaceFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
                var typeFilter = (CmbUnitTypeFilter?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
                var catalog = BuildPlacementCatalog(isDoodadMode: false, q, raceFilter, typeFilter);
                LstToolPalette.ItemsSource = catalog;
                HydratePaletteIconsAsync(catalog);
            }
            else
            {
                IEnumerable<W3PlacedUnit> units = _currentProject.PlacedUnits;
                if (!string.IsNullOrEmpty(q))
                {
                    units = units.Where(u =>
                        u.Rawcode.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        u.JassVariableName.Contains(q, StringComparison.OrdinalIgnoreCase));
                }
                LstToolPalette.ItemsSource = units.ToList();
            }
        }
        else if (mode == 1)
        {
            if (CmbPaletteSource?.SelectedIndex == 1)
            {
                LstToolPalette.ItemsSource = BuildPlacementCatalog(isDoodadMode: true, q);
            }
            else
            {
                IEnumerable<W3PlacedDoodad> doodads = _currentProject.PlacedDoodads;
                if (!string.IsNullOrEmpty(q))
                {
                    doodads = doodads.Where(d =>
                        d.Rawcode.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        d.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
                }
                LstToolPalette.ItemsSource = doodads.Take(500).ToList();
            }
        }
        else if (isRegionMode)
        {
            IEnumerable<W3MapRegion> regs = _currentProject.Regions;
            if (!string.IsNullOrEmpty(q))
            {
                regs = regs.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            LstToolPalette.ItemsSource = regs.ToList();
        }
        else
        {
            IEnumerable<W3MapCamera> cams = _currentProject.Cameras;
            if (!string.IsNullOrEmpty(q))
            {
                cams = cams.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            LstToolPalette.ItemsSource = cams.ToList();
        }

        Sync3DEditorMode();
    }

    private void MenuSelectTerrainPalette_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        if (FloatingToolPalette != null)
            FloatingToolPalette.Visibility = Visibility.Visible;
        if (CmbPaletteMode != null)
            CmbPaletteMode.SelectedIndex = 3;
    }

    private void PopulateTerrainTextureSwatches()
    {
        if (WpTerrainTextures == null) return;
        WpTerrainTextures.Children.Clear();
        _terrainTextureButtons.Clear();

        if (_currentProject?.Terrain?.GroundTiles == null || _currentProject.Terrain.GroundTiles.Count == 0)
            return;

        if (_terrainBrush.TextureIndex >= _currentProject.Terrain.GroundTiles.Count)
            _terrainBrush.TextureIndex = 0;

        for (int i = 0; i < _currentProject.Terrain.GroundTiles.Count; i++)
        {
            int idx = i;
            string code = _currentProject.Terrain.GroundTiles[i];
            string displayName = TerrainBrushService.GetTilesetDisplayName(code);
            string hex = TerrainBrushService.GetTilesetSwatchHex(code);
            bool selected = idx == _terrainBrush.TextureIndex;

            var btn = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 3, 3),
                Tag = idx,
                ToolTip = $"[{code}] {displayName}",
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                BorderThickness = new Thickness(selected ? 2.5 : 1),
                BorderBrush = new SolidColorBrush(selected ? Color.FromRgb(0x16, 0x7A, 0xFF) : Color.FromRgb(0x60, 0x60, 0x60))
            };
            btn.Click += (_, _) =>
            {
                _terrainBrush.TextureIndex = idx;
                _suppressTerrainUiEvents = true;
                if (ChkApplyTexture != null)
                    ChkApplyTexture.IsChecked = true;
                _suppressTerrainUiEvents = false;
                UpdateTerrainTextureSwatchHighlights();
                SyncTerrainBrushToViewport();
            };
            _terrainTextureButtons.Add(btn);
            WpTerrainTextures.Children.Add(btn);
        }
    }

    private void UpdateTerrainTextureSwatchHighlights()
    {
        foreach (var btn in _terrainTextureButtons)
        {
            bool sel = btn.Tag is int i && i == _terrainBrush.TextureIndex;
            btn.BorderThickness = new Thickness(sel ? 2.5 : 1);
            btn.BorderBrush = new SolidColorBrush(sel ? Color.FromRgb(0x16, 0x7A, 0xFF) : Color.FromRgb(0x60, 0x60, 0x60));
        }
    }

    private void TerrainOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTerrainUiEvents) return;
        SyncTerrainBrushToViewport();
    }

    private void BtnCliffTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked || clicked.Tag is not string tag) return;

        ToggleButton?[] allCliffBtns = { BtnCliffDec, BtnCliffSame, BtnCliffInc, BtnCliffWater, BtnCliffRamp };
        bool isCheckedNow = clicked.IsChecked == true;

        _suppressTerrainUiEvents = true;
        foreach (var btn in allCliffBtns)
        {
            if (btn != null && !ReferenceEquals(btn, clicked))
                btn.IsChecked = false;
        }

        if (isCheckedNow && Enum.TryParse<TerrainCliffTool>(tag, out var parsed))
        {
            _terrainBrush.CliffTool = parsed;
            if (ChkApplyCliff != null)
            {
                ChkApplyCliff.IsChecked = true;
                ChkApplyCliff.Content = parsed switch
                {
                    TerrainCliffTool.DecreaseOne => "Apply Cliff: Bajar 1",
                    TerrainCliffTool.SameLevel => "Apply Cliff: Mismo Nivel",
                    TerrainCliffTool.IncreaseOne => "Apply Cliff: Subir 1",
                    TerrainCliffTool.Water => "Apply Cliff: Agua",
                    TerrainCliffTool.Ramp => "Apply Cliff: Rampa",
                    _ => "Apply Cliff: NONE"
                };
            }
        }
        else
        {
            _terrainBrush.CliffTool = TerrainCliffTool.None;
            if (ChkApplyCliff != null)
            {
                ChkApplyCliff.IsChecked = false;
                ChkApplyCliff.Content = "Apply Cliff: NONE";
            }
        }
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();
    }

    private void BtnHeightTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked || clicked.Tag is not string tag) return;

        ToggleButton?[] allHeightBtns =
        {
            BtnHeightRaise, BtnHeightLower, BtnHeightPlateau, BtnHeightNoise, BtnHeightSmooth,
            BtnHeightSlope, BtnHeightExact, BtnHeightTerrace, BtnHeightErosion
        };
        bool isCheckedNow = clicked.IsChecked == true;
        _terrainStroke.HasSlopeOrigin = false;

        _suppressTerrainUiEvents = true;
        foreach (var btn in allHeightBtns)
        {
            if (btn != null && !ReferenceEquals(btn, clicked))
                btn.IsChecked = false;
        }

        if (isCheckedNow && Enum.TryParse<TerrainHeightTool>(tag, out var parsed))
        {
            _terrainBrush.HeightTool = parsed;
            if (ChkApplyHeight != null)
            {
                ChkApplyHeight.IsChecked = true;
                ChkApplyHeight.Content = $"Apply Height: {parsed.ToString().ToUpperInvariant()}";
            }
        }
        else
        {
            _terrainBrush.HeightTool = TerrainHeightTool.None;
            if (ChkApplyHeight != null)
            {
                ChkApplyHeight.IsChecked = false;
                ChkApplyHeight.Content = "Apply Height: NONE";
            }
        }
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();
    }

    private void PopulateTerrainCliffSelector()
    {
        if (CmbTerrainCliffType == null) return;
        _suppressTerrainUiEvents = true;
        CmbTerrainCliffType.Items.Clear();
        CmbTerrainCliffType.Items.Add(new ComboBoxItem { Content = "Cliff: Auto (Existente)", Tag = -1 });

        if (_currentProject?.Terrain?.CliffTiles != null)
        {
            var cliffDefs = TerrainOperationsService.GetCliffTileCatalog(_baseDataService)
                .GroupBy(c => c.CliffId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _currentProject.Terrain.CliffTiles.Count; i++)
            {
                string code = _currentProject.Terrain.CliffTiles[i];
                string name = cliffDefs.TryGetValue(code, out var n) ? n : code;
                CmbTerrainCliffType.Items.Add(new ComboBoxItem { Content = $"[{code}] {name}", Tag = i });
            }
        }

        int sel = 0;
        for (int i = 0; i < CmbTerrainCliffType.Items.Count; i++)
        {
            if (CmbTerrainCliffType.Items[i] is ComboBoxItem cbi && cbi.Tag is int idx && idx == _terrainBrush.CliffTileIndex)
            {
                sel = i;
                break;
            }
        }
        CmbTerrainCliffType.SelectedIndex = sel;
        if (sel == 0) _terrainBrush.CliffTileIndex = -1;
        _suppressTerrainUiEvents = false;
    }

    private void CmbTerrainCliffType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTerrainUiEvents) return;
        _terrainBrush.CliffTileIndex = CmbTerrainCliffType.SelectedItem is ComboBoxItem cbi && cbi.Tag is int idx ? idx : -1;
        SyncTerrainBrushToViewport();
    }

    private void SldHeightStrength_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _terrainBrush.HeightStrength = (float)Math.Clamp(e.NewValue, 0.25, 2.5);
        if (TxtHeightStrengthLabel != null)
            TxtHeightStrengthLabel.Text = $"Fuerza: {_terrainBrush.HeightStrength:0.##}x";
    }

    private void BtnBoundaryTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked || clicked.Tag is not string tag) return;
        bool isCheckedNow = clicked.IsChecked == true;
        _suppressTerrainUiEvents = true;
        foreach (var b in new[] { BtnBoundaryAdd, BtnBoundaryRemove })
        {
            if (b != null && !ReferenceEquals(b, clicked))
                b.IsChecked = false;
        }
        _terrainBrush.BoundaryTool = isCheckedNow && Enum.TryParse<TerrainBoundaryTool>(tag, out var parsed)
            ? parsed
            : TerrainBoundaryTool.None;
        if (isCheckedNow && BtnTerrainEyedropper != null)
            BtnTerrainEyedropper.IsChecked = false;
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();
    }

    private void BtnPathingTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked || clicked.Tag is not string tag) return;
        bool isCheckedNow = clicked.IsChecked == true;
        _suppressTerrainUiEvents = true;
        ToggleButton?[] pathBtns = { BtnPathWalk, BtnPathBuild, BtnPathFly, BtnPathWalkBuild, BtnPathAll, BtnPathErase };
        foreach (var b in pathBtns)
        {
            if (b != null && !ReferenceEquals(b, clicked))
                b.IsChecked = false;
        }
        _terrainBrush.PathingTool = isCheckedNow && Enum.TryParse<TerrainPathingTool>(tag, out var parsed)
            ? parsed
            : TerrainPathingTool.None;
        if (isCheckedNow)
        {
            if (BtnTerrainEyedropper != null) BtnTerrainEyedropper.IsChecked = false;
            if (ChkShowPathing != null && ChkShowPathing.IsChecked != true)
                ChkShowPathing.IsChecked = true;
        }
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();
    }

    private void BtnTerrainEyedropper_Click(object sender, RoutedEventArgs e)
    {
        SyncTerrainBrushToViewport();
    }

    private void SldBrushSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressTerrainUiEvents) return;
        ApplyBrushSizeValue((int)Math.Round(e.NewValue));
    }

    private void BtnBrushSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag || !int.TryParse(tag, out int size))
            return;
        ApplyBrushSizeValue(size);
    }

    private void ChkTerrainNoLimits_Changed(object sender, RoutedEventArgs e)
    {
        _terrainBrush.NoLimitsMode = ChkTerrainNoLimits?.IsChecked == true;
        SyncTerrainBrushToViewport();
    }

    private void ApplyBrushSizeValue(int size)
    {
        size = Math.Clamp(size, 1, 32);
        _terrainBrush.BrushSize = size;
        if (TxtBrushSizeLabel != null)
            TxtBrushSizeLabel.Text = $"Size: {size}";

        _suppressTerrainUiEvents = true;
        if (SldBrushSize != null && Math.Abs(SldBrushSize.Value - size) > 0.1)
            SldBrushSize.Value = size;
        _suppressTerrainUiEvents = false;

        Button?[] allSizeBtns = { BtnSize1, BtnSize2, BtnSize3, BtnSize5, BtnSize8, BtnSize12 };
        foreach (var b in allSizeBtns)
        {
            if (b == null) continue;
            bool active = b.Tag is string t && int.TryParse(t, out int bs) && bs == size;
            b.SetResourceReference(Control.BackgroundProperty, active ? "ThemeSelectedBg" : "ThemeButtonBg");
            b.SetResourceReference(Control.ForegroundProperty, active ? "ThemeSelectedText" : "Win10Text");
            b.SetResourceReference(Control.BorderBrushProperty, active ? "Win10Accent" : "Win10Border");
        }
        SyncTerrainBrushToViewport();
    }

    private void BtnBrushShape_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tag)
            return;

        _terrainBrush.Shape = tag switch
        {
            "Square" => TerrainBrushShape.Square,
            "Diamond" => TerrainBrushShape.Diamond,
            _ => TerrainBrushShape.Circle
        };
        if (TxtBrushShapeLabel != null)
            TxtBrushShapeLabel.Text = $"Shape: {_terrainBrush.Shape}";

        Button?[] allShapeBtns = { BtnShapeCircle, BtnShapeSquare, BtnShapeDiamond };
        foreach (var b in allShapeBtns)
        {
            if (b == null) continue;
            bool active = b.Tag is string t && t == tag;
            b.SetResourceReference(Control.BackgroundProperty, active ? "ThemeSelectedBg" : "ThemeButtonBg");
            b.SetResourceReference(Control.ForegroundProperty, active ? "ThemeSelectedText" : "Win10Text");
            b.SetResourceReference(Control.BorderBrushProperty, active ? "Win10Accent" : "Win10Border");
        }
        SyncTerrainBrushToViewport();
    }

    private void SyncTerrainBrushToViewport()
    {
        if (Map3DViewport == null || CmbPaletteMode == null) return;

        _terrainBrush.ApplyTexture = ChkApplyTexture?.IsChecked == true;
        _terrainBrush.ApplyBlight = ChkApplyBlight?.IsChecked == true;
        _terrainBrush.ApplyCliff = ChkApplyCliff?.IsChecked == true;
        _terrainBrush.ApplyHeight = ChkApplyHeight?.IsChecked == true;

        if (!_terrainBrush.ApplyCliff && ChkApplyCliff != null)
            ChkApplyCliff.Content = "Apply Cliff: NONE";
        if (!_terrainBrush.ApplyHeight && ChkApplyHeight != null)
            ChkApplyHeight.Content = "Apply Height: NONE";

        bool eyedropper = BtnTerrainEyedropper?.IsChecked == true;
        bool hasTerrainTool =
            _terrainBrush.ApplyTexture ||
            _terrainBrush.ApplyBlight ||
            _terrainBrush.BoundaryTool != TerrainBoundaryTool.None ||
            (_terrainBrush.ApplyCliff && _terrainBrush.CliffTool != TerrainCliffTool.None) ||
            (_terrainBrush.ApplyHeight && _terrainBrush.HeightTool != TerrainHeightTool.None);
        bool hasPathingTool = _terrainBrush.PathingTool != TerrainPathingTool.None;

        bool active = CmbPaletteMode.SelectedIndex == 3
            && _currentProject != null
            && (FloatingToolPalette?.Visibility == Visibility.Visible)
            && (hasTerrainTool || hasPathingTool || eyedropper);

        string shapeStr = _terrainBrush.Shape switch
        {
            TerrainBrushShape.Square => "square",
            TerrainBrushShape.Diamond => "diamond",
            _ => "circle"
        };
        string brushModeStr = eyedropper
            ? "eyedropper"
            : (hasPathingTool ? "pathing" : "terrain");

        Map3DViewport.SetTerrainBrush(
            active,
            _terrainBrush.BrushSize,
            _terrainBrush.Shape == TerrainBrushShape.Square,
            shapeStr,
            brushModeStr);
    }

    private void DisableAllTerrainBrushTools()
    {
        _suppressTerrainUiEvents = true;
        if (ChkApplyTexture != null) ChkApplyTexture.IsChecked = false;
        if (ChkApplyBlight != null) ChkApplyBlight.IsChecked = false;
        if (ChkApplyCliff != null) { ChkApplyCliff.IsChecked = false; ChkApplyCliff.Content = "Apply Cliff: NONE"; }
        if (ChkApplyHeight != null) { ChkApplyHeight.IsChecked = false; ChkApplyHeight.Content = "Apply Height: NONE"; }
        if (BtnTerrainEyedropper != null) BtnTerrainEyedropper.IsChecked = false;
        foreach (var b in new[]
        {
            BtnCliffDec, BtnCliffSame, BtnCliffInc, BtnCliffWater, BtnCliffRamp,
            BtnHeightRaise, BtnHeightLower, BtnHeightPlateau, BtnHeightNoise, BtnHeightSmooth,
            BtnHeightSlope, BtnHeightExact, BtnHeightTerrace, BtnHeightErosion,
            BtnBoundaryAdd, BtnBoundaryRemove,
            BtnPathWalk, BtnPathBuild, BtnPathFly, BtnPathWalkBuild, BtnPathAll, BtnPathErase
        })
        {
            if (b != null) b.IsChecked = false;
        }
        _terrainStroke.HasSlopeOrigin = false;
        _terrainBrush.CliffTool = TerrainCliffTool.None;
        _terrainBrush.HeightTool = TerrainHeightTool.None;
        _terrainBrush.BoundaryTool = TerrainBoundaryTool.None;
        _terrainBrush.PathingTool = TerrainPathingTool.None;
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();
    }

    private async void Map3DViewport_TerrainBrushDabReceived(float wx, float wy, bool isStrokeStart)
    {
        if (_currentProject?.Terrain?.RawW3eBytes == null) return;

        _terrainBrush.NoLimitsMode = ChkTerrainNoLimits?.IsChecked == true;
        if (TxtTargetExactZ != null && float.TryParse(TxtTargetExactZ.Text.Replace(',', '.'), CultureInfo.InvariantCulture, out float exactZ))
            _terrainBrush.TargetExactZ = exactZ;
        if (TxtTerraceStepZ != null && float.TryParse(TxtTerraceStepZ.Text.Replace(',', '.'), CultureInfo.InvariantCulture, out float stepZ))
            _terrainBrush.TerraceStepZ = Math.Clamp(stepZ, 16f, 512f);

        // 2-Point Linear Slope Tool (1st click pins Origin A, 2nd click carves smooth ramp A -> B)
        if (_terrainBrush.ApplyHeight && _terrainBrush.HeightTool == TerrainHeightTool.Slope)
        {
            if (!isStrokeStart) return;
            float sampledZ = TerrainBrushService.InspectCorner(_currentProject, wx, wy)?.WorldZ ?? SampleTerrainHeightAt(wx, wy);
            if (!_terrainStroke.HasSlopeOrigin)
            {
                _terrainStroke.HasSlopeOrigin = true;
                _terrainStroke.SlopeOriginX = wx;
                _terrainStroke.SlopeOriginY = wy;
                _terrainStroke.SlopeOriginZ = sampledZ;
                TxtStatusBarLeft.Text = $"📐 Rampa A→B: Punto A fijado en ({wx:F0}, {wy:F0}, Z={sampledZ:F0}). Haz clic en el destino B para trazar la pendiente.";
                return;
            }

            CommitTerrainStrokeUndo();
            _terrainStrokeSnapshot = (byte[])_currentProject.Terrain.RawW3eBytes.Clone();
            var slopeDab = TerrainBrushService.ApplySlopeBetweenPoints(
                _currentProject,
                _terrainStroke.SlopeOriginX,
                _terrainStroke.SlopeOriginY,
                _terrainStroke.SlopeOriginZ,
                wx,
                wy,
                sampledZ,
                _terrainBrush);
            _terrainStroke.HasSlopeOrigin = false;

            if (slopeDab.Modified)
            {
                MapViewport.MarkViewportDirty();
                UpdateTestButtonState();
                await Map3DViewport.PatchW3eCornersAsync(slopeDab);
                CommitTerrainStrokeUndo();
                TxtStatusBarLeft.Text = $"✔ Pendiente suave esculpida hasta ({wx:F0}, {wy:F0}, Z={sampledZ:F0}).";
            }
            return;
        }

        bool hasTerrainTool =
            _terrainBrush.ApplyTexture ||
            _terrainBrush.ApplyBlight ||
            _terrainBrush.BoundaryTool != TerrainBoundaryTool.None ||
            (_terrainBrush.ApplyCliff && _terrainBrush.CliffTool != TerrainCliffTool.None) ||
            (_terrainBrush.ApplyHeight && _terrainBrush.HeightTool != TerrainHeightTool.None);

        bool hasPathingTool = _terrainBrush.PathingTool != TerrainPathingTool.None;

        if (hasTerrainTool && (isStrokeStart || _terrainStrokeSnapshot == null))
        {
            CommitTerrainStrokeUndo();
            _terrainStrokeSnapshot = (byte[])_currentProject.Terrain.RawW3eBytes.Clone();
        }

        if (hasPathingTool && (isStrokeStart || _pathingStrokeSnapshot == null))
        {
            if (!hasTerrainTool)
                CommitTerrainStrokeUndo();
            _pathingStrokeSnapshot = new Dictionary<int, byte>(_currentProject.Terrain.ManualPathingOverrides);
            _pathingStrokeBounds = null;
        }

        if (hasTerrainTool)
        {
            var dab = TerrainBrushService.ApplyDabDetailed(_currentProject, wx, wy, _terrainBrush, isStrokeStart, _terrainStroke);
            if (dab.Modified)
            {
                MapViewport.MarkViewportDirty();
                UpdateTestButtonState();
                await Map3DViewport.PatchW3eCornersAsync(dab);
            }
        }

        if (hasPathingTool)
        {
            var pdab = PathingService.ApplyPathingBrushDab(_currentProject, _baseDataService, _blpIconService, wx, wy, _terrainBrush);
            if (pdab.Modified)
            {
                _pathingStrokeBounds = _pathingStrokeBounds.HasValue
                    ? (Math.Min(_pathingStrokeBounds.Value.MinSx, pdab.MinSx),
                       Math.Min(_pathingStrokeBounds.Value.MinSy, pdab.MinSy),
                       Math.Max(_pathingStrokeBounds.Value.MaxSx, pdab.MaxSx),
                       Math.Max(_pathingStrokeBounds.Value.MaxSy, pdab.MaxSy))
                    : (pdab.MinSx, pdab.MinSy, pdab.MaxSx, pdab.MaxSy);
                MapViewport.MarkViewportDirty();
                UpdateTestButtonState();
                Map3DViewport.PatchWpmSubcells(pdab);
            }
        }
    }

    private void CommitTerrainStrokeUndo()
    {
        if (_currentProject == null)
            return;

        if (_terrainStrokeSnapshot != null)
        {
            var snapshot = _terrainStrokeSnapshot;
            _terrainStrokeSnapshot = null;
            var edit = TerrainStrokeUndoEdit.TryCreateFromSnapshots(
                "Edición de Terreno",
                _currentProject,
                snapshot,
                ApplyTerrainUndoPatchAsync);
            if (edit != null)
            {
                _undoService.Record(edit);
                MapViewport.MarkViewportDirty();
            }
        }

        if (_pathingStrokeSnapshot != null && _pathingStrokeBounds.HasValue)
        {
            var beforeOverrides = _pathingStrokeSnapshot;
            var afterOverrides = new Dictionary<int, byte>(_currentProject.Terrain.ManualPathingOverrides);
            var bounds = _pathingStrokeBounds.Value;
            _pathingStrokeSnapshot = null;
            _pathingStrokeBounds = null;

            _undoService.Record(new DelegateUndoEdit(
                "Pincel de Pathing (WPM)",
                () => RestoreManualPathingOverridesAndSync(beforeOverrides, bounds),
                () => RestoreManualPathingOverridesAndSync(afterOverrides, bounds)));
        }
        else
        {
            _pathingStrokeSnapshot = null;
            _pathingStrokeBounds = null;
        }
    }

    private void RestoreManualPathingOverridesAndSync(
        Dictionary<int, byte> targetOverrides,
        (int MinSx, int MinSy, int MaxSx, int MaxSy) bounds)
    {
        if (_currentProject?.Terrain == null) return;
        _currentProject.Terrain.ManualPathingOverrides.Clear();
        foreach (var kvp in targetOverrides)
            _currentProject.Terrain.ManualPathingOverrides[kvp.Key] = kvp.Value;

        var wpm = PathingService.BuildUpdatedWpmBytes(_currentProject, _baseDataService, _blpIconService);
        _currentProject.RawMpqFiles["war3map.wpm"] = wpm;
        _currentProject.HasUnitDoodadEdits = true;

        int pw = Math.Max(1, _currentProject.Terrain.GridWidth - 1) * 4;
        int ph = Math.Max(1, _currentProject.Terrain.GridHeight - 1) * 4;
        int minSx = Math.Clamp(bounds.MinSx, 0, pw - 1);
        int maxSx = Math.Clamp(bounds.MaxSx, 0, pw - 1);
        int minSy = Math.Clamp(bounds.MinSy, 0, ph - 1);
        int maxSy = Math.Clamp(bounds.MaxSy, 0, ph - 1);
        int subW = Math.Max(1, maxSx - minSx + 1);
        int subH = Math.Max(1, maxSy - minSy + 1);
        var rect = new byte[subW * subH];
        for (int row = 0; row < subH; row++)
            Buffer.BlockCopy(wpm, 16 + (minSy + row) * pw + minSx, rect, row * subW, subW);

        Map3DViewport.PatchWpmSubcells(new PathingBrushDabResult(true, minSx, minSy, maxSx, maxSy, subW, subH, rect));
        UpdateTestButtonState();
    }

    private void Map3DViewport_TerrainEyedropperPicked(float wx, float wy)
    {
        if (_currentProject == null) return;
        var info = TerrainBrushService.InspectCorner(_currentProject, wx, wy);
        if (info == null) return;

        _suppressTerrainUiEvents = true;
        if (info.TextureIndex >= 0 && info.TextureIndex < _currentProject.Terrain.GroundTiles.Count)
        {
            _terrainBrush.TextureIndex = info.TextureIndex;
            if (ChkApplyTexture != null) ChkApplyTexture.IsChecked = true;
            UpdateTerrainTextureSwatchHighlights();
        }
        if (ChkApplyBlight != null)
            ChkApplyBlight.IsChecked = info.HasBlight;

        if (CmbTerrainCliffType != null)
        {
            for (int i = 0; i < CmbTerrainCliffType.Items.Count; i++)
            {
                if (CmbTerrainCliffType.Items[i] is ComboBoxItem cbi && cbi.Tag is int idx && idx == info.CliffTileIndex)
                {
                    CmbTerrainCliffType.SelectedIndex = i;
                    _terrainBrush.CliffTileIndex = idx;
                    break;
                }
            }
        }
        if (BtnTerrainEyedropper != null && BtnTerrainEyedropper.IsChecked == true)
            BtnTerrainEyedropper.IsChecked = false;
        _suppressTerrainUiEvents = false;
        SyncTerrainBrushToViewport();

        string tileCode = info.TextureIndex < _currentProject.Terrain.GroundTiles.Count
            ? _currentProject.Terrain.GroundTiles[info.TextureIndex]
            : "?";
        if (TxtTargetExactZ != null)
            TxtTargetExactZ.Text = info.WorldZ.ToString("0.#", CultureInfo.InvariantCulture);
        TxtStatusBarLeft.Text = $"Cuentagotas: [{tileCode}] {TerrainBrushService.GetTilesetDisplayName(tileCode)} | Z={info.WorldZ:F0} | Nivel={info.CliffLayer}" +
                                (info.HasBlight ? " | Con Plaga" : "");
    }

    private async void BtnModifyTileset_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject?.Terrain?.RawW3eBytes == null)
        {
            MessageBox.Show(this, "Abre o crea un mapa primero para modificar su Tileset.", "Modify Tileset", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new ModifyTilesetWindow(_currentProject, _baseDataService) { Owner = this };
        if (dlg.ShowDialog() != true || !dlg.Applied) return;

        PopulateTerrainTextureSwatches();
        PopulateTerrainCliffSelector();
        _currentProject.RawMpqFiles["war3mapMap.blp"] = MapShadowAndMinimapService.GenerateMinimapBlp(_currentProject);
        MapViewport.MarkViewportDirty();
        UpdateTestButtonState();
        if (_currentProject.Terrain.RawW3eBytes != null)
            await Map3DViewport.ReloadW3eAsync(_currentProject.Terrain.RawW3eBytes);
        TxtStatusBarLeft.Text = $"Tileset actualizado: '{_currentProject.Terrain.TilesetName}' ({_currentProject.Terrain.GroundTiles.Count} texturas, {_currentProject.Terrain.CliffTiles.Count} acantilados).";
    }

    private void BtnExportHeightmap_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject?.Terrain?.RawW3eBytes == null)
        {
            MessageBox.Show(this, "Abre o crea un mapa primero.", "Exportar Heightmap", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar Heightmap (PNG 16-bit)",
            Filter = "Imagen PNG (*.png)|*.png",
            FileName = Path.GetFileNameWithoutExtension(_currentProject.FileName) + "_heightmap.png"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var (minZ, maxZ) = TerrainOperationsService.ExportHeightmapPng(_currentProject, dlg.FileName);
            TxtStatusBarLeft.Text = $"✔ Heightmap exportado a '{Path.GetFileName(dlg.FileName)}' (Z: {minZ:F0} .. {maxZ:F0}).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error exportando heightmap:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnImportHeightmap_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject?.Terrain?.RawW3eBytes == null)
        {
            MessageBox.Show(this, "Abre o crea un mapa primero.", "Importar Heightmap", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new ImportHeightmapWindow(_currentProject.Terrain) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        try
        {
            CommitTerrainStrokeUndo();
            var snapshot = (byte[])_currentProject.Terrain.RawW3eBytes.Clone();
            int count = TerrainOperationsService.ImportHeightmapFromImage(_currentProject, dlg.SelectedImagePath, dlg.MinZ, dlg.MaxZ, dlg.SmoothPass);
            var edit = TerrainStrokeUndoEdit.TryCreateFromSnapshots("Importar Heightmap", _currentProject, snapshot, ApplyTerrainUndoPatchAsync);
            if (edit != null)
            {
                _undoService.Record(edit);
                MapViewport.MarkViewportDirty();
            }

            _currentProject.RawMpqFiles["war3mapMap.blp"] = MapShadowAndMinimapService.GenerateMinimapBlp(_currentProject);
            MapViewport.MarkViewportDirty();
            UpdateTestButtonState();
            await Map3DViewport.ReloadW3eAsync(_currentProject.Terrain.RawW3eBytes);
            TxtStatusBarLeft.Text = $"✔ Heightmap importado ({count} vértices actualizados, rango Z: {dlg.MinZ:F0}..{dlg.MaxZ:F0}).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error importando heightmap:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ApplyTerrainUndoPatchAsync(TerrainDabResult dab)
    {
        MapViewport.MarkViewportDirty();
        UpdateTestButtonState();
        await Map3DViewport.PatchW3eCornersAsync(dab);
    }

    private void UpdateUndoRedoMenuState()
    {
        if (MenuEditUndo != null)
        {
            MenuEditUndo.IsEnabled = _undoService.CanUndo;
            MenuEditUndo.Header = _undoService.CanUndo
                ? $"Deshacer: {_undoService.NextUndoDescription}"
                : "Deshacer";
        }
        if (MenuEditRedo != null)
        {
            MenuEditRedo.IsEnabled = _undoService.CanRedo;
            MenuEditRedo.Header = _undoService.CanRedo
                ? $"Rehacer: {_undoService.NextRedoDescription}"
                : "Rehacer";
        }
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        CommitTerrainStrokeUndo();
        var desc = _undoService.Undo();
        if (desc != null)
            TxtStatusBarLeft.Text = $"Deshecho: {desc}";
    }

    private void BtnRedo_Click(object sender, RoutedEventArgs e)
    {
        CommitTerrainStrokeUndo();
        var desc = _undoService.Redo();
        if (desc != null)
            TxtStatusBarLeft.Text = $"Rehecho: {desc}";
    }

    private void ApplyToolPaletteLayoutMode(bool useUnitIconGrid)
    {
        if (LstToolPalette == null) return;

        if (useUnitIconGrid)
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(LstToolPalette, ScrollBarVisibility.Disabled);
            LstToolPalette.ItemsPanel = (ItemsPanelTemplate)LstToolPalette.FindResource("PaletteIconWrapPanel");
            LstToolPalette.ItemTemplate = (DataTemplate)LstToolPalette.FindResource("PaletteUnitIconTemplate");
            LstToolPalette.ItemContainerStyle = (Style)LstToolPalette.FindResource("PaletteIconItemContainerStyle");
        }
        else
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(LstToolPalette, ScrollBarVisibility.Auto);
            LstToolPalette.ItemsPanel = (ItemsPanelTemplate)LstToolPalette.FindResource("PaletteTextPanel");
            LstToolPalette.ItemTemplate = (DataTemplate)LstToolPalette.FindResource("PaletteTextItemTemplate");
            LstToolPalette.ItemContainerStyle = null;
        }
    }

    private void CmbPaletteMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshToolPaletteList();
    private void TxtPaletteFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshToolPaletteList();

    private void LstToolPalette_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (LstToolPalette.SelectedItem is CatalogPaletteItem &&
            TglModePlace != null && TglModePlace.IsChecked != true)
        {
            _suppressPaletteModeEvents = true;
            TglModePlace.IsChecked = true;
            if (TglModeSelect != null) TglModeSelect.IsChecked = false;
            _suppressPaletteModeEvents = false;
            Sync3DEditorMode();
        }
    }

    private void LstToolPalette_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstToolPalette.SelectedItem == null)
        {
            Sync3DEditorMode();
            return;
        }

        if (LstToolPalette.SelectedItem is CatalogPaletteItem)
        {
            _suppressPaletteModeEvents = true;
            if (TglModePlace != null) TglModePlace.IsChecked = true;
            if (TglModeSelect != null) TglModeSelect.IsChecked = false;
            _suppressPaletteModeEvents = false;
            Sync3DEditorMode();
            return;
        }

        MapViewport.SelectAndFocusEntity(LstToolPalette.SelectedItem);
        if (LstToolPalette.SelectedItem is W3PlacedUnit u)
        {
            Map3DViewport.SelectEntity("unit", u.CreationNumber, focus: true);
        }
        else if (LstToolPalette.SelectedItem is W3PlacedDoodad d)
        {
            Map3DViewport.SelectEntity("doodad", d.CreationNumber, focus: true);
        }
        else if (LstToolPalette.SelectedItem is W3MapRegion r)
        {
            _selectedRegion = r;
            if (TxtSelectedRegionName != null) TxtSelectedRegionName.Text = r.Name;
            Map3DViewport.SelectRegion(r.CreationNumber, focus: true);
        }
        else if (LstToolPalette.SelectedItem is W3MapCamera cam)
        {
            int camIdx = _currentProject?.Cameras.IndexOf(cam) ?? -1;
            if (camIdx >= 0)
                Map3DViewport.SelectCamera(camIdx, focus: true);
            else
                Map3DViewport.FocusCameraPreset(cam);
        }
    }

    private void BtnPaletteCenterSelected_Click(object sender, RoutedEventArgs e)
    {
        var target = LstToolPalette.SelectedItem ?? MapViewport.SelectedEntity;
        if (target == null) return;
        MapViewport.SelectAndFocusEntity(target);
        if (target is W3PlacedUnit u)
            Map3DViewport.SelectEntity("unit", u.CreationNumber, focus: true);
        else if (target is W3PlacedDoodad d)
            Map3DViewport.SelectEntity("doodad", d.CreationNumber, focus: true);
        else if (target is W3MapRegion r)
            Map3DViewport.SelectRegion(r.CreationNumber, focus: true);
        else if (target is W3MapCamera cam)
            Map3DViewport.FocusCameraPreset(cam);
    }

    private void MenuPaletteUnits_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        FloatingToolPalette.Visibility = Visibility.Visible;
        CmbPaletteMode.SelectedIndex = 0;
    }

    private void MenuPaletteDoodads_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        FloatingToolPalette.Visibility = Visibility.Visible;
        CmbPaletteMode.SelectedIndex = 1;
    }

    private void MenuPaletteRegions_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        FloatingToolPalette.Visibility = Visibility.Visible;
        CmbPaletteMode.SelectedIndex = 2;
    }

    private void MenuToggleToolPalette_Click(object sender, RoutedEventArgs e)
    {
        FloatingToolPalette.Visibility = FloatingToolPalette.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        SyncTerrainBrushToViewport();
    }

    private void MenuToggleGrid_Click(object sender, RoutedEventArgs e)
    {
        _gridLevel = (_gridLevel + 1) % 4;
        ChkShowGrid.IsChecked = _gridLevel > 0;
        string label = _gridLevel switch
        {
            1 => "Pequeña (128)",
            2 => "Mediana (512)",
            3 => "Grande (2048)",
            _ => "Oculta"
        };
        TxtStatusBarLeft.Text = $"Cuadrícula (G): {label}";
        Sync3DLayersAndRegions();
    }

    private void MenuCycleTerrainMode_Click(object sender, RoutedEventArgs e)
    {
        _terrainViewMode = (_terrainViewMode + 1) % 3;
        string label = _terrainViewMode switch
        {
            1 => "Wireframe (Malla)",
            2 => "Oculto",
            _ => "Texturado"
        };
        TxtStatusBarLeft.Text = $"Terreno (T): {label}";
        Sync3DLayersAndRegions();
    }

    private void BtnGameViewSettings_Click(object sender, RoutedEventArgs e)
    {
        TabMapViewport.IsSelected = true;
        if (MenuToggleLighting != null) MenuToggleLighting.IsChecked = true;
        if (MenuToggleFog != null) MenuToggleFog.IsChecked = true;
        if (MenuToggleShadows != null) MenuToggleShadows.IsChecked = true;
        if (MenuToggleSky != null) MenuToggleSky.IsChecked = true;
        if (MenuToggleWeather != null) MenuToggleWeather.IsChecked = true;
        _current3DCameraDistance = 1650f;
        _current3DCameraAngleDeg = 90f;
        MapViewport.ResetCameraToStandardEditorView();
        Map3DViewport?.ApplyGameViewSettings();
        TxtStatusBarLeft.Text = "Vista de Juego WC3 1.27b aplicada (V: 1650, 304°, Niebla/Cielo/Clima/Sombras ON).";
    }

    private void MenuLockGameView_Click(object sender, RoutedEventArgs e)
    {
        if (MenuLockGameView != null && !ReferenceEquals(sender, MenuLockGameView))
            MenuLockGameView.IsChecked = !MenuLockGameView.IsChecked;
        bool locked = MenuLockGameView?.IsChecked == true;
        Sync3DLayersAndRegions();
        TxtStatusBarLeft.Text = locked
            ? "🔒 Bloqueado a Vista de Juego (Shift+V: solo paneo permitido)."
            : "🔓 Vista de Juego desbloqueada (cámara libre).";
    }

    private void MenuViewOption_Click(object sender, RoutedEventArgs e)
    {
        Sync3DLayersAndRegions();
    }

    private void MenuTogglePathing_Click(object sender, RoutedEventArgs e) => ChkShowPathing.IsChecked = !(ChkShowPathing.IsChecked == true);
    private void MenuToggleBounds_Click(object sender, RoutedEventArgs e) => ChkShowBounds.IsChecked = !(ChkShowBounds.IsChecked == true);
    private void MenuToggleWeather_Click(object sender, RoutedEventArgs e)
    {
        if (MenuToggleWeather != null && !ReferenceEquals(sender, MenuToggleWeather))
            MenuToggleWeather.IsChecked = !MenuToggleWeather.IsChecked;
        Sync3DLayersAndRegions();
    }
    private void MenuToggleUnits_Click(object sender, RoutedEventArgs e)
    {
        MapViewport.ShowUnits = !MapViewport.ShowUnits;
        MapViewport.InvalidateVisual();
        Sync3DLayersAndRegions();
    }
    private void MenuToggleDoodads_Click(object sender, RoutedEventArgs e) => ChkShowDoodads.IsChecked = !(ChkShowDoodads.IsChecked == true);
    private void MenuToggleRegions_Click(object sender, RoutedEventArgs e) => ChkShowRegions.IsChecked = !(ChkShowRegions.IsChecked == true);

    private void BtnOpenSelectedUnitInF6_Click(object sender, RoutedEventArgs e)
    {
        var (cat, rawcode) = MapViewport.SelectedEntity switch
        {
            W3PlacedUnit u => (W3ObjectCategory.Units, u.Rawcode),
            W3PlacedDoodad d => (W3ObjectCategory.Destructables, d.Rawcode),
            _ => (W3ObjectCategory.Units, string.Empty)
        };

        OpenOrFocusObjectEditorWindow(cat, rawcode);
    }

    private void BtnCopySelectedJassVar_Click(object sender, RoutedEventArgs e)
    {
        var textToCopy = MapViewport.SelectedEntity switch
        {
            W3PlacedUnit u => u.JassVariableName,
            W3MapRegion r => r.JassVariableName,
            W3PlacedDoodad d => d.Rawcode,
            _ => string.Empty
        };

        if (!string.IsNullOrEmpty(textToCopy))
        {
            Clipboard.SetText(textToCopy);
            TxtStatusBarLeft.Text = $"Identificador copiado al portapapeles: {textToCopy}";
        }
    }

    // ==================== TRIGGERS & vJASS (F4) ====================

    private static string StripColorCodes(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(text, @"\|c[0-9a-fA-F]{8}|\|r|\|n", " ").Trim();
    }

    private void SelectTriggerNode(TriggerNode node)
    {
        if (node.Kind == TriggerNodeKind.Category && node.Children.Count > 0)
        {
            node = node.Children[0];
        }

        _activeTriggerNode = node;
        _suppressEditorEvents = true;
        CodeEditor.Text = node.Code ?? string.Empty;
        CodeEditor.ScrollToHome();
        _suppressEditorEvents = false;
        _mainCodeIde.RefreshFolding();

        TxtActiveTriggerTitle.Text = node.Name;
        TxtActiveTriggerMeta.Text = $"({node.CategoryName} • {CodeEditor.LineCount:N0} líneas)";
    }

    private void TreeTriggers_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TriggerNode node && node.Kind != TriggerNodeKind.Category)
        {
            SelectTriggerNode(node);
        }
    }

    private void CodeEditor_TextChanged(object sender, EventArgs e)
    {
        if (_suppressEditorEvents || _currentProject == null || _activeTriggerNode == null)
            return;

        var oldCode = _activeTriggerNode.Code;
        var newCode = CodeEditor.Text;
        if (oldCode == newCode)
            return;

        _activeTriggerNode.Code = newCode;
        _activeTriggerNode.IsModified = true;
        _mapMpqService.SynchronizeTriggerEditIntoScript(_currentProject, _activeTriggerNode, oldCode, newCode);
    }

    private void TxtTreeFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_currentProject == null)
            return;

        var q = TxtTreeFilter.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            TreeTriggers.ItemsSource = _currentProject.TriggerTree;
            return;
        }

        var filtered = _currentProject.AllTriggerNodes
            .Where(n => n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        n.Code.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        TreeTriggers.ItemsSource = filtered;
    }

    private void TxtCodeSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            BtnFindInCode_Click(sender, e);
    }

    private void BtnFindInCode_Click(object sender, RoutedEventArgs e)
    {
        TabTriggers.IsSelected = true;
        var query = TxtCodeSearch.Text;
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(CodeEditor.Text))
            return;

        var startPos = CodeEditor.SelectionStart + CodeEditor.SelectionLength;
        if (startPos >= CodeEditor.Text.Length)
            startPos = 0;

        var idx = CodeEditor.Text.IndexOf(query, startPos, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 && startPos > 0)
            idx = CodeEditor.Text.IndexOf(query, 0, StringComparison.OrdinalIgnoreCase);

        if (idx >= 0)
        {
            CodeEditor.Select(idx, query.Length);
            var line = CodeEditor.Document.GetLineByOffset(idx).LineNumber;
            CodeEditor.ScrollToLine(line);
            CodeEditor.Focus();
        }
    }

    private void BtnNewVjassTrigger_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
            return;

        TabTriggers.IsSelected = true;
        var newName = $"NuevoSistema_{_currentProject.AllTriggerNodes.Count + 1}";
        var template = $@"// Trigger: {newName}
library {newName} initializer Init
    globals
        private constant integer SPELL_ID = 'A000'
    endglobals

    private function OnAction takes nothing returns nothing
        local unit caster = GetTriggerUnit()
        // Lógica compatible con Warcraft III 1.27b
        set caster = null
    endfunction

    private function Init takes nothing returns nothing
        local trigger t = CreateTrigger()
        call TriggerRegisterAnyUnitEventBJ(t, EVENT_PLAYER_UNIT_SPELL_EFFECT)
        call TriggerAddAction(t, function OnAction)
        set t = null
    endfunction
endlibrary
";
        var node = new TriggerNode
        {
            Name = newName,
            Kind = TriggerNodeKind.LibraryOrScope,
            CategoryName = "Scripts vJASS (war3map.wct)",
            Code = template,
            IsModified = true,
            StartLineInMapJ = 1
        };

        _currentProject.TriggerTree.Add(node);
        _currentProject.AllTriggerNodes.Add(node);
        _currentProject.RawMapScript += "\r\n" + template;
        SelectTriggerNode(node);
    }

    // ==================== GESTOR DE IMPORTACIONES (F12) ====================

    private static readonly HashSet<string> StandardWc3MpqRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "ReplaceableTextures", "Units", "Textures", "Doodads", "UI", "Sound",
        "Abilities", "Buildings", "Objects", "Scripts", "Fonts", "TerrainArt",
        "Splats", "Environment", "SharedModels", "war3mapImported"
    };

    private bool _syncingImportSelection;

    private List<W3ImportedFile> GetSelectedImportedFiles()
    {
        if (RbImportViewTiles?.IsChecked == true && LstImportTiles != null)
            return LstImportTiles.SelectedItems.OfType<W3ImportedFile>().ToList();
        return GridImports?.SelectedItems.OfType<W3ImportedFile>().ToList() ?? new List<W3ImportedFile>();
    }

    private void RefreshImportsGrid()
    {
        if (_currentProject == null)
            return;

        IEnumerable<W3ImportedFile> list = _currentProject.Imports.Where(i => !i.IsDeleted);
        if (!_settings.ShowInternalMapFilesInImports)
        {
            list = list.Where(i => !i.IsInternalSystemFile);
        }

        if (CmbImportCategory?.SelectedItem is ComboBoxItem { Tag: string catTag } && catTag != "all")
        {
            list = list.Where(i => string.Equals(i.CategoryKey, catTag, StringComparison.OrdinalIgnoreCase));
        }

        var filter = TxtImportFilter?.Text.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(filter))
        {
            list = list.Where(i =>
                i.MpqPath.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                i.FileCategory.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        var visible = list.ToList();
        GridImports.ItemsSource = visible;
        if (LstImportTiles != null)
            LstImportTiles.ItemsSource = visible;

        if (RbImportViewTiles?.IsChecked == true)
            PopulateVisibleImportThumbnails(visible);

        UpdateImportsSummary(visible);
        UpdateImportInspectorPreview(GetSelectedImportedFiles().FirstOrDefault());
    }

    private void PopulateVisibleImportThumbnails(IEnumerable<W3ImportedFile> items)
    {
        if (_currentProject == null)
            return;

        foreach (var item in items)
        {
            if (item.HasThumbnail || !item.IsImagePreviewable)
                continue;

            var bmp = TryDecodeImportedImage(item, out _, out _);
            if (bmp != null)
                item.Thumbnail = bmp;
        }
    }

    private BitmapSource? TryDecodeImportedImage(W3ImportedFile item, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (_currentProject == null)
            return null;

        try
        {
            if (_blpIconService.TryGetTexturePixels(item.MpqPath, _currentProject, out var px, out width, out height) && width > 0 && height > 0)
            {
                return IconProcessorService.PixelsToBitmapSource(px, width, height);
            }

            if (item.Data != null && item.Data.Length > 0)
            {
                var ext = Path.GetExtension(item.MpqPath).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
                {
                    using var ms = new MemoryStream(item.Data);
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.StreamSource = ms;
                    bi.EndInit();
                    bi.Freeze();
                    width = bi.PixelWidth;
                    height = bi.PixelHeight;
                    return bi;
                }
            }
        }
        catch
        {
            // Ignore unreadable textures
        }

        return null;
    }

    private void UpdateImportsSummary(IReadOnlyCollection<W3ImportedFile>? visibleOverride = null)
    {
        if (TxtImportsSummary == null)
            return;

        var visible = visibleOverride ?? (GridImports.ItemsSource as IReadOnlyCollection<W3ImportedFile>) ?? Array.Empty<W3ImportedFile>();
        long totalBytes = visible.Sum(f => f.SizeBytes);
        string totalSizeStr = totalBytes < 1024
            ? $"{totalBytes} B"
            : totalBytes < 1024 * 1024
                ? $"{totalBytes / 1024.0:F1} KB"
                : $"{totalBytes / (1024.0 * 1024.0):F2} MB";

        int selectedCount = GetSelectedImportedFiles().Count;
        TxtImportsSummary.Text = selectedCount > 0
            ? $"{visible.Count:N0} archivo(s) visibles • {totalSizeStr} total • {selectedCount} seleccionado(s)"
            : $"{visible.Count:N0} archivo(s) visibles • {totalSizeStr} total";
    }

    private void UpdateImportInspectorPreview(W3ImportedFile? item)
    {
        if (ImgImportPreview == null || TxtImportPreviewMeta == null || TxtImportEditPath == null)
            return;

        if (item == null)
        {
            ImgImportPreview.Source = null;
            TxtImportPreviewPlaceholder.Text = "Sin selección";
            TxtImportPreviewPlaceholder.Visibility = Visibility.Visible;
            TxtImportPreviewMeta.Text = "Selecciona un archivo para previsualizar.";
            TxtImportEditPath.Text = string.Empty;
            TxtImportInspectorDetails.Text = string.Empty;
            return;
        }

        TxtImportEditPath.Text = item.MpqPath;
        TxtImportInspectorDetails.Text = $"Tipo: {item.FileCategory}\nTamaño: {item.SizeFormatted}\nEstado: {item.Status}";

        if (item.IsImagePreviewable)
        {
            var bmp = TryDecodeImportedImage(item, out int w, out int h);
            if (bmp != null)
            {
                if (!item.HasThumbnail)
                    item.Thumbnail = bmp;
                ImgImportPreview.Source = bmp;
                TxtImportPreviewPlaceholder.Visibility = Visibility.Collapsed;
                TxtImportPreviewMeta.Text = $"{item.TypeBadge} • {w} × {h} px • {item.SizeFormatted}";
                return;
            }
        }

        ImgImportPreview.Source = null;
        TxtImportPreviewPlaceholder.Text = item.TypeBadge;
        TxtImportPreviewPlaceholder.Visibility = Visibility.Visible;
        TxtImportPreviewMeta.Text = $"{item.FileNameOnly} ({item.SizeFormatted})";
    }

    private void CmbImportCategory_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            RefreshImportsGrid();
    }

    private void ImportViewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || GridImports == null || LstImportTiles == null)
            return;

        bool tiles = RbImportViewTiles?.IsChecked == true;
        GridImports.Visibility = tiles ? Visibility.Collapsed : Visibility.Visible;
        LstImportTiles.Visibility = tiles ? Visibility.Visible : Visibility.Collapsed;

        if (tiles && LstImportTiles.ItemsSource is IEnumerable<W3ImportedFile> items)
            PopulateVisibleImportThumbnails(items);

        UpdateImportsSummary();
    }

    private void GridImports_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingImportSelection) return;
        _syncingImportSelection = true;
        try
        {
            UpdateImportInspectorPreview(GridImports.SelectedItem as W3ImportedFile);
            UpdateImportsSummary();
        }
        finally
        {
            _syncingImportSelection = false;
        }
    }

    private void LstImportTiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingImportSelection) return;
        _syncingImportSelection = true;
        try
        {
            UpdateImportInspectorPreview(LstImportTiles.SelectedItem as W3ImportedFile);
            UpdateImportsSummary();
        }
        finally
        {
            _syncingImportSelection = false;
        }
    }

    private void ImportsView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !IsTextInputFocused())
        {
            BtnDeleteImportedFile_Click(sender, e);
            e.Handled = true;
        }
    }

    private void TxtImportEditPath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnApplyImportPath_Click(sender, e);
            e.Handled = true;
        }
    }

    private void BtnApplyImportPath_Click(object sender, RoutedEventArgs e)
    {
        var item = GetSelectedImportedFiles().FirstOrDefault();
        if (item == null) return;
        var newPath = TxtImportEditPath.Text.Trim().Replace('/', '\\');
        if (string.IsNullOrWhiteSpace(newPath)) return;

        if (item.IsInternalSystemFile)
        {
            MessageBox.Show(this, "No se recomienda renombrar archivos internos esenciales del sistema de Warcraft III.", "Archivo Protegido", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        item.MpqPath = newPath;
        item.IsPendingWrite = true;
        item.Status = "Ruta actualizada (Pendiente guardar)";
        UpdateImportInspectorPreview(item);
        UpdateTestButtonState();
    }

    private void BtnStripImportedPrefix_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedImportedFiles().Where(f => !f.IsInternalSystemFile).ToList();
        if (selected.Count == 0) return;

        int updated = 0;
        foreach (var item in selected)
        {
            const string prefix = @"war3mapImported\";
            if (item.MpqPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                item.MpqPath = item.MpqPath.Substring(prefix.Length);
                item.IsPendingWrite = true;
                item.Status = "Ruta actualizada (Pendiente guardar)";
                updated++;
            }
        }

        if (updated > 0)
        {
            UpdateImportInspectorPreview(selected.FirstOrDefault());
            UpdateTestButtonState();
            TxtStatusBarLeft.Text = $"Se quitó el prefijo 'war3mapImported\\' en {updated} archivo(s).";
        }
    }

    private void TxtImportFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshImportsGrid();

    private void ImportsGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void ImportsGrid_Drop(object sender, DragEventArgs e)
    {
        if (_currentProject == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] entries)
        {
            ImportExternalFiles(entries);
        }
    }

    private void BtnImportFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
        {
            MessageBox.Show(this, "Abre primero un mapa (.w3x / .w3m).", "Importaciones", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Importar archivos al mapa (.mdx, .blp, .tga, .mp3, .wav)",
            Multiselect = true,
            Filter = "Recursos de Warcraft III (*.mdx;*.mdl;*.blp;*.tga;*.mp3;*.wav;*.txt;*.slk)|*.mdx;*.mdl;*.blp;*.tga;*.mp3;*.wav;*.txt;*.slk|Todos los archivos (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            ImportExternalFiles(dlg.FileNames);
        }
    }

    private void BtnImportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
        {
            MessageBox.Show(this, "Abre primero un mapa (.w3x / .w3m).", "Importaciones", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFolderDialog
        {
            Title = "Selecciona una carpeta para importar con todas sus subcarpetas"
        };

        if (dlg.ShowDialog(this) == true && Directory.Exists(dlg.FolderName))
        {
            ImportExternalFiles(new[] { dlg.FolderName });
        }
    }

    private void ImportExternalFiles(IEnumerable<string> paths)
    {
        if (_currentProject == null)
            return;

        var added = 0;
        foreach (var entryPath in paths)
        {
            if (Directory.Exists(entryPath))
            {
                var rootFolderName = Path.GetFileName(entryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                bool isStandardRoot = StandardWc3MpqRoots.Contains(rootFolderName);

                foreach (var filePath in Directory.EnumerateFiles(entryPath, "*", SearchOption.AllDirectories))
                {
                    var relPath = Path.GetRelativePath(entryPath, filePath).Replace('/', '\\');
                    string mpqPath;
                    if (isStandardRoot)
                    {
                        mpqPath = Path.Combine(rootFolderName, relPath).Replace('/', '\\');
                    }
                    else
                    {
                        var firstSeg = relPath.Split('\\')[0];
                        mpqPath = StandardWc3MpqRoots.Contains(firstSeg)
                            ? relPath
                            : Path.Combine("war3mapImported", rootFolderName, relPath).Replace('/', '\\');
                    }

                    UpsertImportedAsset(filePath, mpqPath);
                    added++;
                }
            }
            else if (File.Exists(entryPath))
            {
                var fileName = Path.GetFileName(entryPath);
                var ext = Path.GetExtension(entryPath).ToLowerInvariant();
                var defaultMpqPath = ext is ".blp" or ".tga" && fileName.StartsWith("BTN", StringComparison.OrdinalIgnoreCase)
                    ? @"ReplaceableTextures\CommandButtons\" + fileName
                    : ext is ".blp" or ".tga" && fileName.StartsWith("DISBTN", StringComparison.OrdinalIgnoreCase)
                        ? @"ReplaceableTextures\CommandButtonsDisabled\" + fileName
                        : @"war3mapImported\" + fileName;

                UpsertImportedAsset(entryPath, defaultMpqPath);
                added++;
            }
        }

        RefreshImportsGrid();
        UpdateTestButtonState();
        TxtStatusBarLeft.Text = $"Se importaron {added} archivo(s). Presiona Ctrl+S para guardar en el MPQ.";
    }

    private void UpsertImportedAsset(string diskPath, string mpqPath)
    {
        if (_currentProject == null)
            return;

        var bytes = File.ReadAllBytes(diskPath);
        var existing = _currentProject.Imports.FirstOrDefault(i => i.MpqPath.Equals(mpqPath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Data = bytes;
            existing.SizeBytes = bytes.Length;
            existing.IsPendingWrite = true;
            existing.IsDeleted = false;
            existing.Thumbnail = null;
            existing.Status = "Reemplazado (Pendiente guardar)";
        }
        else
        {
            _currentProject.Imports.Add(new W3ImportedFile
            {
                MpqPath = mpqPath,
                SizeBytes = bytes.Length,
                Data = bytes,
                IsPendingWrite = true,
                Status = "Nuevo (Pendiente guardar)"
            });
        }
        _blpIconService.InvalidateIcon(mpqPath);
    }

    private void BtnExportSelectedFile_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedImportedFiles().Where(f => f.Data != null).ToList();
        if (selected.Count == 0)
            return;

        if (selected.Count == 1)
        {
            var item = selected[0];
            var dlg = new SaveFileDialog
            {
                FileName = Path.GetFileName(item.MpqPath),
                Filter = "Todos los archivos (*.*)|*.*"
            };

            if (dlg.ShowDialog(this) == true)
            {
                File.WriteAllBytes(dlg.FileName, item.Data!);
                TxtStatusBarLeft.Text = $"Archivo extraído a: {dlg.FileName}";
            }
            return;
        }

        var folderDlg = new OpenFolderDialog
        {
            Title = $"Selecciona carpeta destino para exportar {selected.Count} archivo(s)"
        };

        if (folderDlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(folderDlg.FolderName))
        {
            int count = 0;
            foreach (var imp in selected)
            {
                var safeRelPath = imp.MpqPath.Replace('/', Path.DirectorySeparatorChar);
                var fullDest = Path.Combine(folderDlg.FolderName, safeRelPath);
                var dir = Path.GetDirectoryName(fullDest);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(fullDest, imp.Data!);
                count++;
            }
            TxtStatusBarLeft.Text = $"Se exportaron {count} archivo(s) seleccionados en: {folderDlg.FolderName}";
        }
    }

    private void BtnExportAllFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
            return;

        var baseDir = Path.Combine(
            Path.GetDirectoryName(_currentProject.FilePath) ?? _settings.DefaultMapsDir,
            Path.GetFileNameWithoutExtension(_currentProject.FilePath) + "_Extraido");

        Directory.CreateDirectory(baseDir);
        var count = 0;
        foreach (var imp in _currentProject.Imports.Where(i => !i.IsDeleted && i.Data != null))
        {
            var safeRelPath = imp.MpqPath.Replace('/', Path.DirectorySeparatorChar);
            var fullDest = Path.Combine(baseDir, safeRelPath);
            var dir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullDest, imp.Data!);
            count++;
        }

        MessageBox.Show(this, $"Se extrajeron {count} archivos del MPQ en:\n{baseDir}", "Extracción Completa", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnDeleteImportedFile_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedImportedFiles();
        if (selected.Count == 0)
            return;

        int deleted = 0;
        int protectedSkipped = 0;
        foreach (var item in selected)
        {
            if (item.IsInternalSystemFile)
            {
                protectedSkipped++;
                continue;
            }
            item.IsDeleted = true;
            deleted++;
        }

        if (deleted == 0 && protectedSkipped > 0)
        {
            MessageBox.Show(
                this,
                LocalizationService.L(
                    "Los archivos internos esenciales del sistema de Warcraft III están protegidos contra eliminación para evitar corromper el mapa.",
                    "Essential internal Warcraft III system files are protected from deletion to prevent map corruption."),
                LocalizationService.L("Archivo del Sistema Protegido", "Protected System File"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        RefreshImportsGrid();
        UpdateTestButtonState();
        TxtStatusBarLeft.Text = protectedSkipped > 0
            ? $"Se eliminaron {deleted} archivo(s) ({protectedSkipped} archivo(s) de sistema protegidos omitidos)."
            : $"Se eliminaron {deleted} archivo(s) importado(s).";
    }

    // ==================== VARIABLES GLOBALES Y BÚSQUEDA GLOBAL ====================

    private void RefreshGlobalVariablesGrid()
    {
        if (_currentProject == null)
            return;

        IEnumerable<W3GlobalVariable> vars = _currentProject.GlobalVariables;
        var q = TxtVarFilter.Text.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            vars = vars.Where(v =>
                v.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                v.Type.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        GridGlobalVars.ItemsSource = vars.ToList();
    }

    private void TxtVarFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshGlobalVariablesGrid();

    private void TxtGlobalSearchQuery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            BtnExecuteGlobalSearch_Click(sender, e);
    }

    private void BtnExecuteGlobalSearch_Click(object sender, RoutedEventArgs e)
    {
        _globalSearchResults.Clear();
        if (_currentProject == null)
            return;

        var query = TxtGlobalSearchQuery.Text.Trim();
        if (string.IsNullOrEmpty(query))
            return;

        foreach (var trig in _currentProject.AllTriggerNodes.Where(n => n.Kind != TriggerNodeKind.RootScript))
        {
            var lines = trig.Code.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    _globalSearchResults.Add(new CompilerDiagnostic
                    {
                        Source = "Trigger / vJASS",
                        TriggerOrFile = trig.Name,
                        Line = i + 1,
                        Message = lines[i].Trim()
                    });
                }
            }
        }

        foreach (var obj in _currentProject.Objects)
        {
            if (obj.Rawcode.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                obj.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                obj.TooltipBasic.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                obj.TooltipExtended.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _globalSearchResults.Add(new CompilerDiagnostic
                {
                    Source = $"Objeto ({obj.CategoryLabel})",
                    TriggerOrFile = $"[{obj.Rawcode}] {StripColorCodes(obj.Name)}",
                    Line = 0,
                    Message = StripColorCodes(obj.TooltipExtended)
                });
            }
        }

        TxtGlobalSearchCount.Text = $"{_globalSearchResults.Count} coincidencia(s)";
    }

    private void GridGlobalSearchResults_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_currentProject == null || GridGlobalSearchResults.SelectedItem is not CompilerDiagnostic item)
            return;

        if (item.Source.StartsWith("Trigger", StringComparison.OrdinalIgnoreCase))
        {
            var node = _currentProject.AllTriggerNodes.FirstOrDefault(n => n.Name == item.TriggerOrFile);
            if (node != null)
            {
                SelectTriggerNode(node);
                TabTriggers.IsSelected = true;
                if (item.Line > 0 && item.Line <= CodeEditor.LineCount)
                {
                    var docLine = CodeEditor.Document.GetLineByNumber(item.Line);
                    CodeEditor.Select(docLine.Offset, docLine.Length);
                    CodeEditor.ScrollToLine(item.Line);
                    CodeEditor.Focus();
                }
            }
        }
        else if (item.TriggerOrFile.StartsWith("[") && item.TriggerOrFile.Length >= 6)
        {
            var rawcode = item.TriggerOrFile.Substring(1, 4);
            var obj = _currentProject?.Objects.FirstOrDefault(o => o.Rawcode == rawcode);
            if (obj != null)
            {
                OpenOrFocusObjectEditorWindow(obj.Category, rawcode);
            }
        }
    }

    // ==================== VALIDACIÓN JASSHELPER / PJASS Y TESTEO F9 ====================

    private async void BtnValidateJass_Click(object sender, RoutedEventArgs e)
    {
        await SaveAndCompileMapAsync();
    }

    private void GridDiagnostics_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridDiagnostics.SelectedItem is not CompilerDiagnostic diag || diag.Line <= 0)
            return;

        int targetLine = diag.Line;
        if (_currentProject != null)
        {
            var (mappedNode, localLine) = JassKnowledgeService.MapScriptLineToTrigger(_currentProject, diag.Line);
            var targetNode = mappedNode ?? _currentProject.AllTriggerNodes.FirstOrDefault(n => n.Kind == TriggerNodeKind.RootScript);
            if (targetNode != null)
            {
                if (_activeTriggerNode != targetNode)
                    SelectTriggerNode(targetNode);
                targetLine = mappedNode != null ? localLine : diag.Line;
            }
        }

        TabTriggers.IsSelected = true;
        if (targetLine <= CodeEditor.LineCount)
        {
            var lineObj = CodeEditor.Document.GetLineByNumber(targetLine);
            CodeEditor.Select(lineObj.Offset, lineObj.Length);
            CodeEditor.ScrollToLine(targetLine);
            CodeEditor.Focus();
        }
    }

    // ==================== ABRIR, GUARDAR, COMPILAR Y TESTEAR MAPA ====================

    private bool _isClosingConfirmed;
    private bool _isMapCompiledAndReady;

    public void UpdateTestButtonState()
    {
        bool canTest = _currentProject != null && _isMapCompiledAndReady && !_currentProject.HasUnsavedChanges;
        if (BtnTestMap != null)
            BtnTestMap.IsEnabled = canTest;
        if (MenuTestMap != null)
            MenuTestMap.IsEnabled = canTest;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosingConfirmed)
            return;

        if (_currentProject != null && _currentProject.HasUnsavedChanges)
        {
            var res = MessageBox.Show(
                this,
                $"¿Desea guardar y compilar los cambios realizados en el mapa '{_currentProject.FileName}' antes de salir?",
                "Warcraft III World Editor",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (res == MessageBoxResult.Yes)
            {
                bool saved = false;
                try
                {
                    saved = Task.Run(async () => await SaveAndCompileMapAsync()).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Error al guardar el mapa: {ex.Message}", "Error al guardar", MessageBoxButton.OK, MessageBoxImage.Error);
                    e.Cancel = true;
                    return;
                }

                if (!saved)
                {
                    e.Cancel = true;
                    return;
                }
            }
            // Si seleccionó No o el guardado fue exitoso:
            // e.Cancel permanece false para que WPF continúe el cierre con normalidad.
            // NO se debe llamar a Close() de nuevo aquí.
        }

        _isClosingConfirmed = true;
        WpfGraphicsRecoveryService.MarkWindowClosing(this);
        PersistWorkspaceLayout();

        try
        {
            SafeCloseChildWindow(_standaloneObjectEditorWindow, nameof(_standaloneObjectEditorWindow));
            _standaloneObjectEditorWindow = null;

            SafeCloseChildWindow(_standaloneTriggerEditorWindow, nameof(_standaloneTriggerEditorWindow));
            _standaloneTriggerEditorWindow = null;

            SafeCloseChildWindow(_standaloneIconManagerWindow, nameof(_standaloneIconManagerWindow));
            _standaloneIconManagerWindow = null;

            SafeCloseChildWindow(_standaloneOptimizerWindow, nameof(_standaloneOptimizerWindow));
            _standaloneOptimizerWindow = null;

            SafeCloseChildWindow(_standaloneMapMediaWindow, nameof(_standaloneMapMediaWindow));
            _standaloneMapMediaWindow = null;

            SafeCloseChildWindow(_standaloneSoundEditorWindow, nameof(_standaloneSoundEditorWindow));
            _standaloneSoundEditorWindow = null;

            SafeCloseChildWindow(_standaloneAiEditorWindow, nameof(_standaloneAiEditorWindow));
            _standaloneAiEditorWindow = null;

            SafeCloseChildWindow(_standaloneCampaignEditorWindow, nameof(_standaloneCampaignEditorWindow));
            _standaloneCampaignEditorWindow = null;

            SafeCloseChildWindow(_standaloneImportsWindow, nameof(_standaloneImportsWindow));
            _standaloneImportsWindow = null;

            SafeCloseChildWindow(_standaloneGlobalSearchWindow, nameof(_standaloneGlobalSearchWindow));
            _standaloneGlobalSearchWindow = null;

            if (_embeddedTriggerEditorWindow != null)
            {
                try { _embeddedTriggerEditorWindow.ShutdownEmbedded(); _embeddedTriggerEditorWindow.Close(); }
                catch (Exception ex) { AppLogger.Warn("MainWindow.OnClosing", "Error shutting down embedded TriggerEditorWindow.", ex); }
                _embeddedTriggerEditorWindow = null;
                _embeddedTriggerEditorContent = null;
            }
            SafeCloseChildWindow(_embeddedIconManagerWindow, nameof(_embeddedIconManagerWindow));
            _embeddedIconManagerWindow = null;
            _embeddedIconManagerContent = null;

            SafeCloseChildWindow(_embeddedOptimizerWindow, nameof(_embeddedOptimizerWindow));
            _embeddedOptimizerWindow = null;
            _embeddedOptimizerContent = null;

            SafeCloseChildWindow(_embeddedMapMediaWindow, nameof(_embeddedMapMediaWindow));
            _embeddedMapMediaWindow = null;
            _embeddedMapMediaContent = null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow.OnClosing", "Error cleaning up child windows on exit.", ex);
        }
    }

    private async void BtnCloseMap_Click(object sender, RoutedEventArgs e)
    {
        if (!await PromptSaveIfModifiedAsync("antes de cerrar el mapa"))
            return;

        CloseCurrentMap();
    }

    private void CloseCurrentMap()
    {
        _currentProject = null;
        _isMapCompiledAndReady = false;
        UpdateTestButtonState();
        Title = "Warcraft III World Editor (1.27b) - [Sin mapa cargado]";

        try
        {
            if (_standaloneObjectEditorWindow != null && _standaloneObjectEditorWindow.IsLoaded)
            {
                _standaloneObjectEditorWindow.LoadProject(null);
            }
            if (_standaloneTriggerEditorWindow != null && _standaloneTriggerEditorWindow.IsLoaded)
            {
                _standaloneTriggerEditorWindow.LoadProject(null);
            }
            if (_standaloneIconManagerWindow != null && _standaloneIconManagerWindow.IsLoaded)
            {
                _standaloneIconManagerWindow.SetProject(null);
            }
            if (_standaloneOptimizerWindow != null && _standaloneOptimizerWindow.IsLoaded)
            {
                _standaloneOptimizerWindow.SetProject(null);
            }
            if (_standaloneMapMediaWindow != null && _standaloneMapMediaWindow.IsLoaded)
            {
                _standaloneMapMediaWindow.SetProject(null, null);
            }
            if (_standaloneSoundEditorWindow != null && _standaloneSoundEditorWindow.IsLoaded)
            {
                _standaloneSoundEditorWindow.SetProject(null);
            }
            if (_standaloneAiEditorWindow != null && _standaloneAiEditorWindow.IsLoaded)
            {
                _standaloneAiEditorWindow.SetProject(null);
            }
            _embeddedTriggerEditorWindow?.LoadProject(null);
            _embeddedIconManagerWindow?.SetProject(null);
            _embeddedOptimizerWindow?.SetProject(null);
            _embeddedMapMediaWindow?.SetProject(null, null);
            _embeddedSoundEditorWindow?.SetProject(null);
            _embeddedAiEditorWindow?.SetProject(null);

            _terrainStrokeSnapshot = null;
            _undoService.Clear();
            EmbeddedObjectEditor.LoadProject(null);
            TreeTriggers.ItemsSource = null;
            GridDiagnostics.ItemsSource = null;
            GridImports.ItemsSource = null;
            GridGlobalVars.ItemsSource = null;
            ImgSidebarMinimap.Source = null;
            MapViewport.LoadProject(null);
            Map3DViewport.LoadMap(null);
            RefreshToolPaletteList();

            TxtStatusBarLeft.Text = string.Empty;
            TxtStatusBarRight.Text = string.Empty;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MainWindow.CloseCurrentMap", "Error resetting UI state while closing map.", ex);
        }
    }

    private async Task<bool> PromptSaveIfModifiedAsync(string actionContext)
    {
        if (_currentProject == null || !_currentProject.HasUnsavedChanges)
            return true;

        var res = MessageBox.Show(
            this,
            $"¿Desea guardar y compilar los cambios realizados en el mapa '{_currentProject.FileName}' {actionContext}?",
            "Warcraft III World Editor",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Cancel)
            return false;

        if (res == MessageBoxResult.Yes)
        {
            return await SaveAndCompileMapAsync();
        }

        return true; // Descartar cambios y continuar
    }

    private async void BtnNewMap_Click(object sender, RoutedEventArgs e)
    {
        if (!await PromptSaveIfModifiedAsync("antes de crear un nuevo mapa"))
            return;

        var dlg = new NewMapWindow(_baseDataService, _settings.Warcraft3Dir)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.CreatedMapPath))
        {
            await LoadMapFileAsync(dlg.CreatedMapPath);
            TxtStatusBarLeft.Text = $"✔ Nuevo mapa creado y cargado en Editor de Terreno 3D: {Path.GetFileName(dlg.CreatedMapPath)}";
        }
    }

    private async void BtnOpenMap_Click(object sender, RoutedEventArgs e)
    {
        if (!await PromptSaveIfModifiedAsync("antes de abrir otro mapa"))
            return;

        var dlg = new OpenFileDialog
        {
            Title = "Abrir Mapa de Warcraft III 1.27b (.w3x / .w3m)",
            InitialDirectory = Directory.Exists(_settings.DefaultMapsDir) ? _settings.DefaultMapsDir : @"F:\WARCRAFT",
            Filter = "Mapas de Warcraft III (*.w3x;*.w3m)|*.w3x;*.w3m|Todos los archivos (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await LoadMapFileAsync(dlg.FileName);
        }
    }

    private static void EnsureGlobalTriggerDeclaration(ref string script, string triggerVarName)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(
                script,
                $@"(?m)^\s*trigger\s+{System.Text.RegularExpressions.Regex.Escape(triggerVarName)}\b"))
        {
            return;
        }

        var decl = $"    trigger {triggerVarName} = null\r\n";
        var idx = script.IndexOf("endglobals", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            script = script.Insert(idx, decl);
        }
        else
        {
            script = "globals\r\n" + decl + "endglobals\r\n\r\n" + script;
        }
    }

    public Task<bool> SaveAndCompileMapAsync() => SaveAndCompileMapAsync(forceFullCompile: false);

    public async Task<bool> SaveAndCompileMapAsync(bool forceFullCompile)
    {
        CommitTerrainStrokeUndo();
        if (_currentProject == null)
        {
            MessageBox.Show(this, "No hay ningún mapa cargado para guardar.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // Smart Fast Save: si el usuario solo editó terreno, objetos, imports o constantes (sin tocar triggers ni
        // entidades/regiones/cámaras/escenario que modifican war3map.j) y el MPQ ya tiene script válido, omitimos
        // JassHelper/PJass para guardar al instante sin sobreescribir el script compilado.
        bool hasScriptRelatedEdits =
            _currentProject.HasTriggerStructureEdits ||
            _currentProject.HasScenarioEdits ||
            _currentProject.HasUnitDoodadEdits ||
            _currentProject.HasRegionEdits ||
            _currentProject.HasCameraEdits ||
            _currentProject.HasSoundEdits ||
            _currentProject.AllTriggerNodes.Any(t => t.IsModified);

        bool hasExistingValidScript =
            !string.IsNullOrWhiteSpace(_currentProject.RawMapScript) &&
            (_isMapCompiledAndReady ||
             _currentProject.RawMpqFiles.ContainsKey("war3map.j") ||
             _currentProject.RawMpqFiles.ContainsKey(@"scripts\war3map.j"));

        bool useSmartFastSave = _settings.EnableSmartFastSave && !forceFullCompile && !hasScriptRelatedEdits && hasExistingValidScript;

        MapProgressWindow? progressWin = null;
        try
        {
            var sw = Stopwatch.StartNew();
            TxtStatusBarLeft.Text = useSmartFastSave
                ? "⚡ Guardado rápido inteligente (sin cambios de script — omitiendo compilador)..."
                : "Compilando y validando código JASS/vJASS del mapa (JassHelper / PJass)...";

            if (IsLoaded && IsVisible)
            {
                progressWin = new MapProgressWindow(
                    useSmartFastSave ? "World Editor — Guardado Rápido..." : "World Editor — Guardando Mapa...",
                    _currentProject.FileName,
                    useSmartFastSave
                        ? "Empaquetando cambios de terreno / objetos / imports (script sin cambios)..."
                        : "Sincronizando variables globales y triggers GUI...")
                {
                    Owner = this
                };
                progressWin.Show();
                progressWin.UpdateProgress(useSmartFastSave ? 35 : 10,
                    useSmartFastSave
                        ? "Omitiendo JassHelper (script sin cambios)..."
                        : "Sincronizando variables globales (udg_*) y triggers GUI...");
                await Task.Yield();
            }

            string sourceScriptBeforeCompile = _currentProject.RawMapScript;
            bool hadCompiledScriptDiff = false;

            if (!useSmartFastSave)
            {
                // 0. Sincronizar variables globales udg_* con globals ... endglobals
                JassKnowledgeService.SyncGlobalVariablesToScript(_currentProject);

                // 1. Inyectar y sincronizar todos los disparadores GUI en el script de mapa
                var guiTriggers = _currentProject.AllTriggerNodes.Where(n => n.Kind == TriggerNodeKind.GuiTrigger).ToList();
                if (guiTriggers.Count > 0)
                {
                    var sbGui = new StringBuilder();
                    var sbInits = new StringBuilder();

                    foreach (var g in guiTriggers)
                    {
                        var cleanName = System.Text.RegularExpressions.Regex.Replace(g.Name, @"[^A-Za-z0-9_]", "_");
                        if (string.IsNullOrWhiteSpace(cleanName)) cleanName = "Untitled";

                        // Asegurar declaración de la variable global de trigger
                        var scriptRef = _currentProject.RawMapScript;
                        EnsureGlobalTriggerDeclaration(ref scriptRef, $"gg_trg_{cleanName}");
                        _currentProject.RawMapScript = scriptRef;

                        bool alreadyInScript = System.Text.RegularExpressions.Regex.IsMatch(
                            _currentProject.RawMapScript,
                            $@"function\s+InitTrig_{System.Text.RegularExpressions.Regex.Escape(cleanName)}\b");

                        if (!alreadyInScript)
                        {
                            var code = string.IsNullOrWhiteSpace(g.Code) || g.IsModified ? g.GenerateJassFromGui() : g.Code;
                            g.Code = code;

                            sbGui.AppendLine($"// Trigger: {g.Name}");
                            sbGui.AppendLine(code);
                            sbGui.AppendLine();

                            if (g.IsEnabled)
                                sbInits.AppendLine($"    call InitTrig_{cleanName}()");
                        }
                        else if (g.IsEnabled)
                        {
                            // Asegurar que InitCustomTriggers invoque el trigger aunque sus funciones ya existieran en el script
                            JassKnowledgeService.EnsureTriggerCallAndGlobal(_currentProject, cleanName, ensureInitCall: true);
                        }
                    }

                    if (sbGui.Length > 0)
                    {
                        if (_currentProject.RawMapScript.Contains("function InitCustomTriggers takes nothing returns nothing"))
                        {
                            _currentProject.RawMapScript = _currentProject.RawMapScript.Replace(
                                "function InitCustomTriggers takes nothing returns nothing",
                                sbGui.ToString() + "\nfunction InitCustomTriggers takes nothing returns nothing\n" + sbInits.ToString());
                        }
                        else if (_currentProject.RawMapScript.Contains("function main takes nothing returns nothing"))
                        {
                            _currentProject.RawMapScript = _currentProject.RawMapScript.Replace(
                                "function main takes nothing returns nothing",
                                sbGui.ToString() + "\nfunction main takes nothing returns nothing\n" + sbInits.ToString());
                        }
                        else
                        {
                            _currentProject.RawMapScript += "\n" + sbGui.ToString();
                        }
                    }
                }

                // 2. Sincronizar cambios del mundo (escenario/unidades/regiones) al script antes de compilar
                // para que los triggers referencien variables generadas y el código fuente conserve los cambios tras guardar.
                _mapMpqService.SyncWorldEditsToScript(_currentProject);

                // 3. Ejecutar compilación y validación del script (+ Auto-Null anti-leaks si está activo)
                progressWin?.UpdateProgress(28, "Compilando y validando código JASS / vJASS (JassHelper / PJass)...");
                await Task.Yield();

                sourceScriptBeforeCompile = _currentProject.RawMapScript;
                var compileRes = await _compilerService.ValidateAndCompileAsync(sourceScriptBeforeCompile, _settings, _currentProject.FileName);

                _diagnostics.Clear();
                foreach (var d in compileRes.Diagnostics)
                    _diagnostics.Add(d);

                _mainCodeIde.UpdateDiagnostics(_diagnostics);

                if (_standaloneTriggerEditorWindow != null && _standaloneTriggerEditorWindow.IsLoaded)
                {
                    _standaloneTriggerEditorWindow.UpdateDiagnostics(_diagnostics);
                }
                _embeddedTriggerEditorWindow?.UpdateDiagnostics(_diagnostics);

                var hasErrors = compileRes.Diagnostics.Any(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase)) || !compileRes.Success;

                if (hasErrors)
                {
                    progressWin?.Close();
                    progressWin = null;

                    _isMapCompiledAndReady = false;
                    UpdateTestButtonState();

                    TxtStatusBarLeft.Text = $"❌ Compilación fallida: se encontraron errores de sintaxis en '{_currentProject.FileName}'.";
                    TxtStatusBarRight.Text = "Errores detectados";

                    var errorCount = compileRes.Diagnostics.Count(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase));
                    var errorSample = string.Join("\n", compileRes.Diagnostics
                        .Where(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                        .Take(5)
                        .Select(d => $"• {d.DisplayLine} [{d.TriggerOrFile}]: {d.Message}"));

                    MessageBox.Show(
                        this,
                        $"Se encontraron {errorCount} error(es) de compilación en el mapa:\n\n{errorSample}\n\n" +
                        "Debe corregir los errores de código en el Editor de Triggers antes de poder guardar y probar el mapa en Warcraft III.",
                        "Compilador Warcraft III — Errores Encontrados",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);

                    return false;
                }

                // 3. Compilación limpia: preparar script compilado para guardar en MPQ
                hadCompiledScriptDiff = !string.IsNullOrWhiteSpace(compileRes.CompiledScript) &&
                                        !string.Equals(compileRes.CompiledScript, sourceScriptBeforeCompile, StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(compileRes.CompiledScript))
                {
                    _currentProject.RawMapScript = compileRes.CompiledScript;
                }
            }

            TxtStatusBarLeft.Text = useSmartFastSave
                ? "⚡ Guardado rápido: empaquetando cambios en el archivo MPQ..."
                : "Empaquetando Triggers (F4) y Objetos (F6) en el archivo MPQ...";
            progressWin?.UpdateProgress(48, "Empaquetando datos en archivo MPQ...");
            await Task.Run(() => _mapMpqService.SaveMap(_currentProject, _currentProject.FilePath, (pct, msg) =>
            {
                progressWin?.UpdateProgress(pct, msg);
            }));

            // Solo restaurar el script fuente sin compilar si JassHelper/Auto-Null generó un script compilado distinto
            if (hadCompiledScriptDiff)
            {
                _currentProject.RawMapScript = sourceScriptBeforeCompile;
            }

            var rootScriptNode = _currentProject.AllTriggerNodes.FirstOrDefault(n => n.Kind == TriggerNodeKind.RootScript);
            if (rootScriptNode != null)
            {
                rootScriptNode.Code = _currentProject.RawMapScript;
            }
            sw.Stop();

            progressWin?.UpdateProgress(100, "Mapa guardado con éxito.");
            progressWin?.Close();
            progressWin = null;

            foreach (var node in _currentProject.AllTriggerNodes)
                node.IsModified = false;

            foreach (var obj in _currentProject.Objects)
            {
                obj.IsModified = false;
                foreach (var f in obj.Fields)
                    f.IsModified = false;
            }

            foreach (var imp in _currentProject.Imports)
                imp.IsPendingWrite = false;

            _isMapCompiledAndReady = true;
            UpdateTestButtonState();

            TxtStatusBarLeft.Text = useSmartFastSave
                ? $"⚡ Guardado rápido de '{_currentProject.FileName}' en {sw.Elapsed.TotalSeconds:F2}s (script sin cambios — compilador omitido). ¡Listo (F9)!"
                : $"✔ Mapa '{_currentProject.FileName}' guardado y compilado con éxito en {sw.Elapsed.TotalSeconds:F2}s. ¡Listo para probar (F9)!";
            TxtStatusBarRight.Text = useSmartFastSave
                ? "Guardado rápido | Listo para probar"
                : "Compilación: 0 errores | Listo para probar";

            return true;
        }
        finally
        {
            progressWin?.Close();
        }
    }

    private async void BtnSaveAndCompile_Click(object sender, RoutedEventArgs e)
    {
        await SaveAndCompileMapAsync(forceFullCompile: true);
    }

    private async void BtnSaveMap_Click(object sender, RoutedEventArgs e)
    {
        await SaveAndCompileMapAsync(forceFullCompile: false);
    }

    private async void BtnCalculateShadowsAndSave_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
        {
            MessageBox.Show(this, "Abre un mapa primero para calcular sombras (war3map.shd).", "Calcular Sombras", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            TxtStatusBarLeft.Text = "Calculando sombras reales del mapa (war3map.shd)...";

            MapShadowAndMinimapService.ShadowBakeStats? bakeStats = null;
            byte[] shdBytes = await Task.Run(() =>
            {
                var bytes = MapShadowAndMinimapService.CalculateShadowMapShd(
                    _currentProject,
                    _baseDataService,
                    _blpIconService,
                    out var st,
                    (pct, msg) => Dispatcher.BeginInvoke(() => TxtStatusBarLeft.Text = $"[{pct}%] {msg}"));
                bakeStats = st;
                return bytes;
            });

            _currentProject.RawMpqFiles["war3map.shd"] = shdBytes;
            _currentProject.HasTerrainEdits = true;
            Map3DViewport?.ReloadShadowMap(shdBytes);

            Mouse.OverrideCursor = null;
            bool saved = await SaveAndCompileMapAsync(forceFullCompile: false);
            if (saved && bakeStats != null)
            {
                TxtStatusBarLeft.Text = $"Sombras reales calculadas y mapa guardado ({bakeStats.ShadowedSubcells:N0} subceldas en sombra, {bakeStats.DoodadMeshCount:N0} modelos MDX).";
            }
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            MessageBox.Show(this, $"Error al calcular sombras (war3map.shd):\n\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void CmbTestPlayerSlot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _settings == null) return;
        if (CmbTestPlayerSlot.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int slot))
        {
            _settings.TestPlayerSlot = Math.Clamp(slot, 0, 11);
            _settings.Save();
        }
    }

    private void CmbTestInstanceCount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _settings == null) return;
        if (CmbTestInstanceCount.SelectedItem is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int cnt))
        {
            _settings.TestInstanceCount = Math.Clamp(cnt, 1, 4);
            _settings.Save();
        }
    }

    private void ChkShowHiddenUnits_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _settings == null) return;
        _settings.ShowHiddenUnitsInPalette = ChkShowHiddenUnits.IsChecked == true;
        _settings.Save();
        RefreshToolPaletteList();
    }

    private void BtnCloseAllWar3_Click(object sender, RoutedEventArgs e)
    {
        int closed = TestMapRunnerService.CloseAllWarcraft3Processes();
        TxtStatusBarLeft.Text = closed > 0
            ? $"⏹ Se cerraron {closed} instancia(s) activa(s) de Warcraft III."
            : "No había ninguna instancia activa de Warcraft III abierta.";
    }

    private async void BtnTestMap_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProject == null)
            return;

        if (!_isMapCompiledAndReady || _currentProject.HasUnsavedChanges)
        {
            if (_settings.AutoSaveBeforeTest)
            {
                bool savedOk = await SaveAndCompileMapAsync(forceFullCompile: false);
                if (!savedOk)
                    return;
            }
            else
            {
                MessageBox.Show(
                    this,
                    "El mapa tiene cambios sin guardar o no ha sido compilado.\n\n" +
                    "Por favor haga clic en '💾 Guardar (Ctrl+S / F7)' primero para compilar y guardar el mapa antes de probarlo.",
                    "Compilación Requerida",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
        }

        try
        {
            int slot = _settings.TestPlayerSlot;
            int instances = _settings.TestInstanceCount;
            if (CmbTestPlayerSlot?.SelectedItem is ComboBoxItem { Tag: string sTag } && int.TryParse(sTag, out int parsedSlot))
                slot = Math.Clamp(parsedSlot, 0, 11);
            if (CmbTestInstanceCount?.SelectedItem is ComboBoxItem { Tag: string iTag } && int.TryParse(iTag, out int parsedInst))
                instances = Math.Clamp(parsedInst, 1, 4);

            TxtStatusBarLeft.Text = instances > 1
                ? $"Lanzando {instances} ventanas de Warcraft III 1.27b para prueba LAN..."
                : $"Lanzando '{_currentProject.FileName}' como Jugador {slot + 1} en Warcraft III 1.27b...";

            string mapPath = _currentProject.FilePath;
            var statusProgress = new Progress<string>(msg => TxtStatusBarLeft.Text = msg);
            await Task.Run(() => TestMapRunnerService.LaunchTestMap(mapPath, _settings, slot, instances, statusProgress));

            TxtStatusBarLeft.Text = instances > 1
                ? $"▶ {instances} instancias abiertas en modo ventana (crea partida LAN con 'Maps\\Test\\WorldEditTestMap')."
                : $"▶ Jugando '{_currentProject.FileName}' en Warcraft III 1.27b (Jugador {slot + 1}).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo lanzar Warcraft III 1.27b:\n{ex.Message}", "Error Test Runner", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnBrowseWar3Dir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Seleccionar carpeta donde se encuentra Warcraft III 1.27b (war3.exe)",
            InitialDirectory = Directory.Exists(_settings.Warcraft3Dir) ? _settings.Warcraft3Dir : @"F:\WARCRAFT"
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.Warcraft3Dir = dlg.FolderName;
            _settings.Save();
            await InitializeBaseMpqAsync();

            if (_currentProject != null)
            {
                MapViewport.LoadProject(_currentProject);
                ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
                EmbeddedObjectEditor.LoadProject(_currentProject);
            }
        }
    }

    private void MenuTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string themeTag })
        {
            var theme = ThemeService.ParseTheme(themeTag);
            ThemeService.ApplyTheme(theme, _settings, saveSettings: true);
            UpdateThemeMenuCheckmarks();
        }
    }

    private void UpdateThemeMenuCheckmarks()
    {
        if (MenuThemeSub == null) return;
        foreach (var item in MenuThemeSub.Items.OfType<MenuItem>())
        {
            if (item.Tag is string tag)
            {
                item.IsChecked = ThemeService.ParseTheme(tag) == ThemeService.CurrentTheme;
            }
        }
    }

    private void MenuLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string langTag })
        {
            var normalized = LocalizationService.NormalizeLanguage(langTag);
            _settings.AppLanguage = normalized;
            _settings.Save();
            LocalizationService.SetLanguage(normalized, notify: true);
        }
    }

    private void OnAppLanguageChanged(string lang)
    {
        Dispatcher.Invoke(() =>
        {
            _baseDataService.RefreshLocalization(_currentProject);
            ApplyMainWindowLocalization();
            RefreshToolPaletteList();
            RefreshImportsGrid();
        });
    }

    private void OnAdvancedViewSettingsChanged()
    {
        Dispatcher.Invoke(() =>
        {
            RefreshImportsGrid();
            MapMpqService.RefreshTriggerTreeAdvancedVisibility(_currentProject, _settings.ShowCompiledScriptInTriggers);
            if (_currentProject != null)
            {
                TreeTriggers.ItemsSource = null;
                TreeTriggers.ItemsSource = _currentProject.TriggerTree;
            }
            if (_standaloneTriggerEditorWindow != null && _standaloneTriggerEditorWindow.IsLoaded)
            {
                _standaloneTriggerEditorWindow.LoadProject(_currentProject);
            }
            _embeddedTriggerEditorWindow?.LoadProject(_currentProject);
        });
    }

    private void ApplyMainWindowLocalization()
    {
        UpdateThemeMenuCheckmarks();
        if (MenuLangEs != null) MenuLangEs.IsChecked = LocalizationService.IsSpanish;
        if (MenuLangEn != null) MenuLangEn.IsChecked = LocalizationService.IsEnglish;
        if (MenuConfigRoot != null) MenuConfigRoot.Header = LocalizationService.L("_Configuración", "_Settings");
        if (MenuLanguageSub != null) MenuLanguageSub.Header = LocalizationService.L("🌐 _Idioma", "🌐 _Language");
        if (MenuThemeSub != null) MenuThemeSub.Header = LocalizationService.L("_Tema Visual", "_Visual Theme");
        if (MenuWar3Dir != null) MenuWar3Dir.Header = LocalizationService.L("Directorio de Warcraft III...", "Warcraft III Directory...");
        if (MenuWindowedMode != null) MenuWindowedMode.Header = LocalizationService.L("Probar Mapa en Modo Ventana (-window)", "Test Map in Windowed Mode (-window)");
        if (MenuModulesSeparateWindows != null) MenuModulesSeparateWindows.Header = LocalizationService.L("Ventana (Abrir Módulos en Ventanas Independientes)", "Windowed Modules (Open Modules in Separate Windows)");
        if (MenuSettingsItem != null) MenuSettingsItem.Header = LocalizationService.L("Opciones y Preferencias...", "Options & Preferences...");
    }

    private void MenuToggleWindowed_Click(object sender, RoutedEventArgs e)
    {
        if (MenuWindowedMode == null)
            return;

        _settings.WindowedMode = MenuWindowedMode.IsChecked;
        _settings.Save();
    }

    private void MenuToggleModulesSeparateWindows_Click(object sender, RoutedEventArgs e)
    {
        if (MenuModulesSeparateWindows == null)
            return;

        _settings.OpenModulesInSeparateWindows = MenuModulesSeparateWindows.IsChecked;
        _settings.Save();
        ResetModuleHostsForModeChange();
    }

    private async void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        var prevDir = _settings.Warcraft3Dir;
        var prevSeparateWindows = _settings.OpenModulesInSeparateWindows;
        var dlg = new SettingsWindow(_settings)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true || !string.Equals(prevDir, _settings.Warcraft3Dir, StringComparison.OrdinalIgnoreCase))
        {
            if (MenuWindowedMode != null)
                MenuWindowedMode.IsChecked = _settings.WindowedMode;
            if (MenuModulesSeparateWindows != null)
                MenuModulesSeparateWindows.IsChecked = _settings.OpenModulesInSeparateWindows;

            if (prevSeparateWindows != _settings.OpenModulesInSeparateWindows)
                ResetModuleHostsForModeChange();

            if (!string.Equals(prevDir, _settings.Warcraft3Dir, StringComparison.OrdinalIgnoreCase))
            {
                await InitializeBaseMpqAsync();
                if (_currentProject != null)
                {
                    MapViewport.LoadProject(_currentProject);
                    ImgSidebarMinimap.Source = MapViewport.MinimapBitmap;
                    EmbeddedObjectEditor.LoadProject(_currentProject);
                }
            }
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== NAVEGACIÓN Y ATAJOS DE TECLADO ====================

    private void BtnFocusMapTab_Click(object sender, RoutedEventArgs e) => ReturnToMapViewport();

    private void UpdateSidebarLightingLabel()
    {
        var name = LightingPresets[_lightingPresetIndex];
        TxtSidebarLighting.Text = _currentProject != null
            ? $"{name} ({_currentProject.Terrain.TilesetName})"
            : name;
    }

    private void BtnLightingPrev_Click(object sender, RoutedEventArgs e)
    {
        _lightingPresetIndex = (_lightingPresetIndex - 1 + LightingPresets.Length) % LightingPresets.Length;
        UpdateSidebarLightingLabel();
        Map3DViewport.SetLightingPreset(LightingPresets[_lightingPresetIndex]);
    }

    private void BtnLightingNext_Click(object sender, RoutedEventArgs e)
    {
        _lightingPresetIndex = (_lightingPresetIndex + 1) % LightingPresets.Length;
        UpdateSidebarLightingLabel();
        Map3DViewport.SetLightingPreset(LightingPresets[_lightingPresetIndex]);
    }

    private void UpdateSidebarSkyLabel()
    {
        if (TxtSidebarSky == null) return;
        TxtSidebarSky.Text = SkyPresets[_skyPresetIndex].Label;
    }

    private void BtnSkyPrev_Click(object sender, RoutedEventArgs e)
    {
        _skyPresetIndex = (_skyPresetIndex - 1 + SkyPresets.Length) % SkyPresets.Length;
        UpdateSidebarSkyLabel();
        Map3DViewport.SetSkyModel(SkyPresets[_skyPresetIndex].Key);
    }

    private void BtnSkyNext_Click(object sender, RoutedEventArgs e)
    {
        _skyPresetIndex = (_skyPresetIndex + 1) % SkyPresets.Length;
        UpdateSidebarSkyLabel();
        Map3DViewport.SetSkyModel(SkyPresets[_skyPresetIndex].Key);
    }
    private void BtnFocusTriggers_Click(object sender, RoutedEventArgs e) => OpenOrFocusTriggerEditorWindow();
    private void BtnFocusObjects_Click(object sender, RoutedEventArgs e) => OpenOrFocusObjectEditorWindow(W3ObjectCategory.Units);
    private void BtnFocusImports_Click(object sender, RoutedEventArgs e) => OpenOrFocusImportsModule();
    private void BtnFocusGlobalSearch_Click(object sender, RoutedEventArgs e) => OpenOrFocusGlobalSearchModule(focusQuery: true);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F3)
        {
            ReturnToMapViewport();
            e.Handled = true;
        }
        else if (e.Key == Key.F4)
        {
            OpenOrFocusTriggerEditorWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            OpenOrFocusSoundEditorWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.F6)
        {
            OpenOrFocusObjectEditorWindow(W3ObjectCategory.Units);
            e.Handled = true;
        }
        else if (e.Key == Key.F7)
        {
            BtnSaveAndCompile_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.F8)
        {
            OpenOrFocusAiEditorWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.F9)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift)
                BtnCloseAllWar3_Click(sender, e);
            else
                BtnTestMap_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.F12)
        {
            OpenOrFocusImportsModule();
            e.Handled = true;
        }
        else if (e.Key == Key.Home && TabMapViewport.IsSelected)
        {
            MapViewport.ResetCameraToFit();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && CmbPaletteMode?.SelectedIndex == 3)
        {
            DisableAllTerrainBrushTools();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            BtnNewMap_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            BtnOpenMap_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            BtnSaveMap_Click(sender, e);
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) ||
                  Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)) &&
                 e.Key == Key.X && TabMapViewport.IsSelected && !IsTextInputFocused() && _hasLastCursorPos)
        {
            bool includeZ = (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;
            CopyCoordinatesToClipboard(_lastCursorWx, _lastCursorWy, _lastCursorWz, includeZ);
            e.Handled = true;
        }
        else if ((Keyboard.Modifiers == ModifierKeys.Control || Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) &&
                 (e.Key == Key.PageUp || e.Key == Key.PageDown) &&
                 TabMapViewport.IsSelected && !IsTextInputFocused() && _selectedEntities.Count > 0)
        {
            float step = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 64f : 16f;
            float deltaZ = e.Key == Key.PageUp ? step : -step;
            NudgeSelectedEntitiesHeight(deltaZ);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z && !IsTextInputFocused())
        {
            BtnUndo_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y && !IsTextInputFocused())
        {
            BtnRedo_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Shift && e.Key == Key.V && TabMapViewport.IsSelected && !IsTextInputFocused())
        {
            MenuLockGameView_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && TabMapViewport.IsSelected && !IsTextInputFocused())
        {
            if (e.Key == Key.G) { MenuToggleGrid_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.T) { MenuCycleTerrainMode_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.V) { BtnGameViewSettings_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.L)
            {
                if (MenuToggleLighting != null) MenuToggleLighting.IsChecked = !MenuToggleLighting.IsChecked;
                Sync3DLayersAndRegions();
                TxtStatusBarLeft.Text = MenuToggleLighting?.IsChecked == true ? "Iluminación DNC (L): Activada" : "Iluminación DNC (L): Desactivada (Fullbright)";
                e.Handled = true;
            }
            else if (e.Key == Key.F)
            {
                if (MenuToggleFog != null) MenuToggleFog.IsChecked = !MenuToggleFog.IsChecked;
                Sync3DLayersAndRegions();
                TxtStatusBarLeft.Text = MenuToggleFog?.IsChecked == true ? "Niebla (F): Activada" : "Niebla (F): Desactivada";
                e.Handled = true;
            }
            else if (e.Key == Key.E || e.Key == Key.W) { MenuToggleWeather_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.P) { MenuTogglePathing_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.B) { MenuToggleBounds_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.U) { MenuToggleUnits_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.D) { MenuToggleDoodads_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.R) { MenuToggleRegions_Click(sender, e); e.Handled = true; }
            else if (e.Key == Key.Enter && _activeSelectedEntity != null)
            {
                OpenSelectedEntityPropertiesDialog();
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && _selectedEntities.Count > 0)
            {
                DeleteEntitiesSelection(_selectedEntities);
                e.Handled = true;
            }
            else if ((e.Key == Key.OemOpenBrackets || e.Key == Key.OemCloseBrackets) && _selectedEntities.Count > 0)
            {
                RotateEntitiesSelection(e.Key == Key.OemOpenBrackets ? -15.0 : 15.0);
                e.Handled = true;
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.B)
        {
            OpenOrFocusGlobalSearchModule(focusQuery: false);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.F)
        {
            BtnFocusGlobalSearch_Click(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && TabMapViewport.IsSelected && !IsTextInputFocused() &&
                 (e.Key == Key.C || e.Key == Key.X || e.Key == Key.V || e.Key == Key.D))
        {
            string act = e.Key == Key.C ? "copy" : e.Key == Key.X ? "cut" : e.Key == Key.V ? "paste" : "duplicate";
            HandleEntityClipboardAction(act, null, null);
            e.Handled = true;
        }
    }

    private void ApplySavedWorkspacePreferences()
    {
        var minW = 900.0;
        var minH = 600.0;
        var vsLeft = SystemParameters.VirtualScreenLeft;
        var vsTop = SystemParameters.VirtualScreenTop;
        var vsRight = vsLeft + Math.Max(1024, SystemParameters.VirtualScreenWidth);
        var vsBottom = vsTop + Math.Max(720, SystemParameters.VirtualScreenHeight);

        Width = Math.Clamp(_settings.WindowWidth, minW, Math.Max(minW, vsRight - vsLeft));
        Height = Math.Clamp(_settings.WindowHeight, minH, Math.Max(minH, vsBottom - vsTop));

        if (_settings.WindowLeft is double left && _settings.WindowTop is double top &&
            double.IsFinite(left) && double.IsFinite(top))
        {
            Left = Math.Clamp(left, vsLeft, Math.Max(vsLeft, vsRight - Width));
            Top = Math.Clamp(top, vsTop, Math.Max(vsTop, vsBottom - Height));
        }

        WindowState = WindowState.Maximized;

        if (MapViewport != null)
            MapViewport.ShowUnits = _settings.ShowUnits;
        if (ChkShowDoodads != null) ChkShowDoodads.IsChecked = _settings.ShowDoodads;
        if (ChkShowRegions != null) ChkShowRegions.IsChecked = _settings.ShowRegions;
        if (ChkShowGrid != null) ChkShowGrid.IsChecked = _settings.ShowGridByDefault;
        if (ChkShowPathing != null) ChkShowPathing.IsChecked = _settings.ShowPathing;
        if (ChkShowBounds != null) ChkShowBounds.IsChecked = _settings.ShowCameraBounds;
        if (MenuToggleWeather != null) MenuToggleWeather.IsChecked = _settings.ShowWeather;
        if (ChkIgnorePathing != null) ChkIgnorePathing.IsChecked = _settings.IgnoreEntityPathing;
        if (ChkShowHiddenUnits != null) ChkShowHiddenUnits.IsChecked = _settings.ShowHiddenUnitsInPalette;
        if (CmbTestPlayerSlot != null)
            CmbTestPlayerSlot.SelectedIndex = Math.Clamp(_settings.TestPlayerSlot, 0, 11);
        if (CmbTestInstanceCount != null)
            CmbTestInstanceCount.SelectedIndex = Math.Clamp(_settings.TestInstanceCount - 1, 0, 3);
        if (FloatingToolPalette != null)
            FloatingToolPalette.Visibility = _settings.ShowToolPalette ? Visibility.Visible : Visibility.Collapsed;

        var presetIdx = Array.FindIndex(LightingPresets, p => string.Equals(p, _settings.LightingPreset, StringComparison.OrdinalIgnoreCase));
        if (presetIdx >= 0)
            _lightingPresetIndex = presetIdx;
        UpdateSidebarLightingLabel();
    }

    private void PersistWorkspaceLayout()
    {
        if (_settings == null)
            return;

        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (bounds.Width >= 640 && bounds.Height >= 480 && double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top))
        {
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
        }

        _settings.ShowUnits = MapViewport?.ShowUnits ?? true;
        _settings.ShowDoodads = ChkShowDoodads?.IsChecked == true;
        _settings.ShowRegions = ChkShowRegions?.IsChecked == true;
        _settings.ShowGridByDefault = ChkShowGrid?.IsChecked == true;
        _settings.ShowPathing = ChkShowPathing?.IsChecked == true;
        _settings.ShowCameraBounds = ChkShowBounds?.IsChecked == true;
        _settings.ShowWeather = MenuToggleWeather?.IsChecked != false;
        _settings.ShowToolPalette = FloatingToolPalette?.Visibility == Visibility.Visible;
        _settings.LightingPreset = LightingPresets[_lightingPresetIndex];
        _settings.Save();
    }

    private void RefreshRecentMapsMenu()
    {
        if (MenuRecentMaps == null)
            return;

        MenuRecentMaps.Items.Clear();
        var recent = _settings.RecentMaps ?? new List<string>();
        if (recent.Count == 0)
        {
            MenuRecentMaps.Items.Add(new MenuItem
            {
                Header = "(Sin mapas recientes)",
                IsEnabled = false
            });
            return;
        }

        for (int i = 0; i < recent.Count; i++)
        {
            var path = recent[i];
            var fileName = Path.GetFileName(path);
            var folder = Path.GetDirectoryName(path) ?? string.Empty;
            var item = new MenuItem
            {
                Header = $"{i + 1}. {fileName}  ({folder})",
                ToolTip = path,
                Tag = path
            };
            item.Click += async (_, _) => await OpenRecentMapAsync(path);
            MenuRecentMaps.Items.Add(item);
        }

        MenuRecentMaps.Items.Add(new Separator());
        var clearItem = new MenuItem { Header = "Limpiar lista de recientes" };
        clearItem.Click += (_, _) =>
        {
            if (_settings != null)
            {
                _settings.RecentMaps?.Clear();
                _settings.Save();
            }
            RefreshRecentMapsMenu();
        };
        MenuRecentMaps.Items.Add(clearItem);
    }

    private async Task OpenRecentMapAsync(string path)
    {
        if (!File.Exists(path))
        {
            var remove = MessageBox.Show(
                this,
                $"No se encontró el archivo:\n{path}\n\n¿Deseas quitarlo de Mapas Recientes?",
                "Mapa no encontrado",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (remove == MessageBoxResult.Yes)
            {
                _settings.RecentMaps.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                _settings.Save();
                RefreshRecentMapsMenu();
            }
            return;
        }

        if (!await PromptSaveIfModifiedAsync("antes de abrir el mapa reciente"))
            return;

        await LoadMapFileAsync(path);
    }

    private bool IsTextInputFocused()
    {
        if (CodeEditor.IsKeyboardFocusWithin)
            return true;
        return Keyboard.FocusedElement is TextBox;
    }
}
