using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using War3Net.Build.Common;
using War3Net.Build.Info;
using W3Studio.Controls;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public sealed class PlayerSlotVm
{
    public int Id { get; set; }
    public int PlayerNumber => Id + 1;
    public string ColorLabel { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public PlayerController Controller { get; set; }
    public PlayerRace Race { get; set; }
    public bool FixedStartLocation { get; set; }
    public float StartX { get; set; }
    public float StartY { get; set; }
}

public sealed class ForceVm : ObservableObject
{
    private string _name = "Force";
    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public ForceFlags Flags { get; set; } = ForceFlags.Allied | ForceFlags.AlliedVictory | ForceFlags.ShareVision;
    public bool[] MemberSlots { get; } = new bool[24];
}

public sealed class TechDataVm : ObservableObject
{
    private string _rawcode = "hfoo";
    private string _label = string.Empty;
    public string Rawcode { get => _rawcode; set { _rawcode = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string Label { get => _label; set { _label = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public bool[] AffectedPlayers { get; } = new bool[24];
    public string Display => $"[{Rawcode}] {(string.IsNullOrWhiteSpace(Label) ? Rawcode : Label)}";
}

public sealed class UpgradeDataVm : ObservableObject
{
    private string _rawcode = "Rhme";
    private string _label = string.Empty;
    private int _level;
    private UpgradeAvailability _availability = UpgradeAvailability.Unavailable;
    public string Rawcode { get => _rawcode; set { _rawcode = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string Label { get => _label; set { _label = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public int Level { get => _level; set { _level = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public UpgradeAvailability Availability { get => _availability; set { _availability = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public bool[] AffectedPlayers { get; } = new bool[24];
    public string Display => $"[{Rawcode}] {(string.IsNullOrWhiteSpace(Label) ? Rawcode : Label)} — {Availability} (Lv {Level})";
}

public sealed class RandomUnitTableVm : ObservableObject
{
    private string _name = "Group 0";
    public int Index { get; set; }
    public string Name { get => _name; set { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string TypesText { get; set; } = "Unit";
    public string SetsText { get; set; } = "100=ngna";
    public string Display => $"#{Index} — {Name}";
}

public sealed class RandomItemTableVm : ObservableObject
{
    private string _name = "Item Table 0";
    public int Index { get; set; }
    public string Name { get => _name; set { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string SetsText { get; set; } = "phea:50, pman:50";
    public string Display => $"#{Index} — {Name}";
}

public partial class ScenarioWindow : Window
{
    private static readonly string[] PlayerColorLabels =
    {
        "1 - Rojo", "2 - Azul", "3 - Teal", "4 - Púrpura",
        "5 - Amarillo", "6 - Naranja", "7 - Verde", "8 - Rosa",
        "9 - Gris", "10 - Azul Claro", "11 - Verde Osc.", "12 - Marrón"
    };

    private readonly MapProject _project;
    private readonly BlpIconService _blpService;
    private readonly Action _onApplied;
    private readonly ObservableCollection<PlayerSlotVm> _players = new();
    private readonly ObservableCollection<ForceVm> _forces = new();
    private readonly ObservableCollection<TechDataVm> _techData = new();
    private readonly ObservableCollection<UpgradeDataVm> _upgradeData = new();
    private readonly ObservableCollection<RandomUnitTableVm> _randomUnitTables = new();
    private readonly ObservableCollection<RandomItemTableVm> _randomItemTables = new();
    private bool _suppressForceUi;
    private bool _suppressExtraUi;
    private int _deltaLeft, _deltaRight, _deltaBottom, _deltaTop;

    public bool TerrainWasResized { get; private set; }

    public ScenarioWindow(MapProject project, BlpIconService blpService, Action onApplied, int initialTabIndex = 0)
    {
        InitializeComponent();
        _project = project;
        _blpService = blpService;
        _onApplied = onApplied;

        if (initialTabIndex >= 0 && initialTabIndex < TabsScenario.Items.Count)
            TabsScenario.SelectedIndex = initialTabIndex;

        PopulateComboBoxes();
        LoadFromProject();
    }

    private void PopulateComboBoxes()
    {
        CmbTileset.ItemsSource = Enum.GetValues<Tileset>();
        CmbWeather.ItemsSource = Enum.GetValues<WeatherType>();
        CmbFogStyle.ItemsSource = Enum.GetValues<FogStyle>();
        ColPlayerController.ItemsSource = Enum.GetValues<PlayerController>();
        ColPlayerRace.ItemsSource = Enum.GetValues<PlayerRace>();
        CmbUpgradeAvailability.ItemsSource = Enum.GetValues<UpgradeAvailability>();
    }

    private MapInfo EnsureMapInfo()
    {
        if (_project.MapInfo != null)
            return _project.MapInfo;

        var info = new MapInfo(MapInfoFormatVersion.v25)
        {
            MapName = _project.MapName,
            MapAuthor = _project.MapAuthor,
            MapDescription = _project.MapDescription,
            RecommendedPlayers = string.IsNullOrWhiteSpace(_project.SuggestedPlayers) ? "Any" : _project.SuggestedPlayers,
            Tileset = Tileset.LordaeronSummer,
            FogStyle = FogStyle.Linear,
            GlobalWeather = WeatherType.None,
            MapFlags = MapFlags.MaskedAreasArePartiallyVisible | MapFlags.ShowWaterWavesOnCliffShores | MapFlags.ShowWaterWavesOnRollingShores | MapFlags.UseItemClassificationSystem
        };
        _project.MapInfo = info;
        return info;
    }

    private void LoadFromProject()
    {
        var info = EnsureMapInfo();

        TxtMapName.Text = _project.ResolveTrigStr(info.MapName);
        TxtMapAuthor.Text = _project.ResolveTrigStr(info.MapAuthor);
        TxtSuggestedPlayers.Text = _project.ResolveTrigStr(info.RecommendedPlayers);
        TxtMapDescription.Text = _project.ResolveTrigStr(info.MapDescription);

        TxtLoadingPath.Text = info.LoadingScreenPath ?? string.Empty;
        TxtLoadingTitle.Text = _project.ResolveTrigStr(info.LoadingScreenTitle);
        TxtLoadingSubtitle.Text = _project.ResolveTrigStr(info.LoadingScreenSubtitle);
        TxtLoadingText.Text = _project.ResolveTrigStr(info.LoadingScreenText);

        CmbTileset.SelectedItem = info.Tileset;
        ChkMaskPartiallyVisible.IsChecked = info.MapFlags.HasFlag(MapFlags.MaskedAreasArePartiallyVisible);
        ChkHideMinimap.IsChecked = info.MapFlags.HasFlag(MapFlags.HideMinimapInPreviewScreens);
        ChkUseCustomForces.IsChecked = info.MapFlags.HasFlag(MapFlags.UseCustomForces);
        ChkFixedPlayerSettings.IsChecked = info.MapFlags.HasFlag(MapFlags.FixedPlayerSettingsForCustomForces);
        ChkWavesCliff.IsChecked = info.MapFlags.HasFlag(MapFlags.ShowWaterWavesOnCliffShores);
        ChkWavesRolling.IsChecked = info.MapFlags.HasFlag(MapFlags.ShowWaterWavesOnRollingShores);
        ChkUseItemClassification.IsChecked = info.MapFlags.HasFlag(MapFlags.UseItemClassificationSystem);
        ChkUseCustomTechtree.IsChecked = info.MapFlags.HasFlag(MapFlags.UseCustomTechtree);
        ChkUseCustomAbilities.IsChecked = info.MapFlags.HasFlag(MapFlags.UseCustomAbilities);
        ChkUseCustomUpgrades.IsChecked = info.MapFlags.HasFlag(MapFlags.UseCustomUpgrades);

        CmbWeather.SelectedItem = info.GlobalWeather;
        ChkHasTerrainFog.IsChecked = info.MapFlags.HasFlag(MapFlags.HasTerrainFog);
        CmbFogStyle.SelectedItem = info.FogStyle;
        TxtFogStart.Text = info.FogStartZ.ToString("0.##", CultureInfo.InvariantCulture);
        TxtFogEnd.Text = info.FogEndZ.ToString("0.##", CultureInfo.InvariantCulture);
        TxtFogDensity.Text = info.FogDensity.ToString("0.###", CultureInfo.InvariantCulture);
        TxtFogColorRgb.Text = $"{info.FogColor.R}, {info.FogColor.G}, {info.FogColor.B}";
        TxtWaterColorRgba.Text = $"{info.WaterTintingColor.R}, {info.WaterTintingColor.G}, {info.WaterTintingColor.B}, {info.WaterTintingColor.A}";

        // Load Players 0..11
        _players.Clear();
        var existingPlayers = info.Players.ToDictionary(p => p.Id);
        for (int i = 0; i < 12; i++)
        {
            if (existingPlayers.TryGetValue(i, out var p))
            {
                _players.Add(new PlayerSlotVm
                {
                    Id = i,
                    ColorLabel = PlayerColorLabels[i],
                    Name = _project.ResolveTrigStr(p.Name),
                    Controller = p.Controller,
                    Race = p.Race,
                    FixedStartLocation = p.Flags.HasFlag(PlayerFlags.FixedStartPosition),
                    StartX = p.StartPosition.X,
                    StartY = p.StartPosition.Y
                });
            }
            else
            {
                var sloc = _project.PlacedUnits.FirstOrDefault(u => u.IsStartLocation && u.PlayerId == i);
                _players.Add(new PlayerSlotVm
                {
                    Id = i,
                    ColorLabel = PlayerColorLabels[i],
                    Name = $"Player {i + 1}",
                    Controller = PlayerController.None,
                    Race = PlayerRace.Human,
                    FixedStartLocation = false,
                    StartX = sloc?.X ?? 0f,
                    StartY = sloc?.Y ?? 0f
                });
            }
        }
        GridPlayers.ItemsSource = _players;

        // Load Forces
        _forces.Clear();
        foreach (var f in info.Forces)
        {
            var vm = new ForceVm
            {
                Name = _project.ResolveTrigStr(f.Name),
                Flags = f.Flags
            };
            for (int pid = 0; pid < 24; pid++)
                vm.MemberSlots[pid] = f.Players[pid];
            _forces.Add(vm);
        }

        if (_forces.Count == 0)
        {
            var defForce = new ForceVm { Name = "Force 1" };
            foreach (var p in _players.Where(p => p.Controller != PlayerController.None))
                defForce.MemberSlots[p.Id] = true;
            _forces.Add(defForce);
        }

        LstForces.ItemsSource = _forces;
        LstForces.SelectedIndex = 0;

        LoadMapSizeAndCameraTab(info);
        LoadTechAndUpgradeTabs(info);
        LoadRandomTablesTab(info);
    }

    private void LoadMapSizeAndCameraTab(MapInfo info)
    {
        _suppressExtraUi = true;
        _deltaLeft = _deltaRight = _deltaBottom = _deltaTop = 0;
        ChkModifyMapBounds.IsChecked = false;
        GrdResizeControls.IsEnabled = false;

        var comp = info.CameraBoundsComplements;
        TxtCompLeft.Text = (comp?.Left ?? 6).ToString(CultureInfo.InvariantCulture);
        TxtCompRight.Text = (comp?.Right ?? 6).ToString(CultureInfo.InvariantCulture);
        TxtCompBottom.Text = (comp?.Bottom ?? 4).ToString(CultureInfo.InvariantCulture);
        TxtCompTop.Text = (comp?.Top ?? 4).ToString(CultureInfo.InvariantCulture);
        _suppressExtraUi = false;
        RefreshMapSizePreview();
    }

    private void RefreshMapSizePreview()
    {
        int oldCellsW = Math.Max(32, _project.Terrain.GridWidth - 1);
        int oldCellsH = Math.Max(32, _project.Terrain.GridHeight - 1);
        int newCellsW = ChkModifyMapBounds.IsChecked == true ? oldCellsW + _deltaLeft + _deltaRight : oldCellsW;
        int newCellsH = ChkModifyMapBounds.IsChecked == true ? oldCellsH + _deltaBottom + _deltaTop : oldCellsH;

        TxtCurrentMapSizeInfo.Text = $"Tamaño actual: {oldCellsW} × {oldCellsH} celdas ({_project.Terrain.GridWidth} × {_project.Terrain.GridHeight} esquinas)";
        TxtNewMapSizePreview.Text = $"Nuevo tamaño al aplicar: {newCellsW} × {newCellsH} celdas (rango 32..480)";
        TxtResizeCenterBadge.Text = $"{newCellsW} × {newCellsH}";
        TxtDeltaLeft.Text = _deltaLeft > 0 ? $"+{_deltaLeft}" : _deltaLeft.ToString(CultureInfo.InvariantCulture);
        TxtDeltaRight.Text = _deltaRight > 0 ? $"+{_deltaRight}" : _deltaRight.ToString(CultureInfo.InvariantCulture);
        TxtDeltaBottom.Text = _deltaBottom > 0 ? $"+{_deltaBottom}" : _deltaBottom.ToString(CultureInfo.InvariantCulture);
        TxtDeltaTop.Text = _deltaTop > 0 ? $"+{_deltaTop}" : _deltaTop.ToString(CultureInfo.InvariantCulture);

        int cL = int.TryParse(TxtCompLeft.Text, out var pl) ? Math.Max(0, pl) : 6;
        int cR = int.TryParse(TxtCompRight.Text, out var pr) ? Math.Max(0, pr) : 6;
        int cB = int.TryParse(TxtCompBottom.Text, out var pb) ? Math.Max(0, pb) : 4;
        int cT = int.TryParse(TxtCompTop.Text, out var pt) ? Math.Max(0, pt) : 4;

        int playW = Math.Max(8, newCellsW - cL - cR);
        int playH = Math.Max(8, newCellsH - cB - cT);
        float offX = -newCellsW * 64f;
        float offY = -newCellsH * 64f;
        float minX = offX + cL * 128f + 256f;
        float maxX = offX + (newCellsW - cR) * 128f - 256f;
        float minY = offY + cB * 128f + 256f;
        float maxY = offY + (newCellsH - cT) * 128f - 256f;

        TxtPlayableAreaSummary.Text = $"Área Jugable: {playW} × {playH} celdas";
        TxtCameraBoundsCoords.Text = $"CameraBounds: ({minX:0}, {minY:0}) .. ({maxX:0}, {maxY:0})";
    }

    private void ChkModifyMapBounds_Changed(object sender, RoutedEventArgs e)
    {
        if (GrdResizeControls == null) return;
        GrdResizeControls.IsEnabled = ChkModifyMapBounds.IsChecked == true;
        RefreshMapSizePreview();
    }

    private void BtnResizeDelta_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int step)) return;

        int oldCellsW = Math.Max(32, _project.Terrain.GridWidth - 1);
        int oldCellsH = Math.Max(32, _project.Terrain.GridHeight - 1);

        int nextL = _deltaLeft, nextR = _deltaRight, nextB = _deltaBottom, nextT = _deltaTop;
        switch (parts[0])
        {
            case "left": nextL += step; break;
            case "right": nextR += step; break;
            case "bottom": nextB += step; break;
            case "top": nextT += step; break;
        }

        int candW = oldCellsW + nextL + nextR;
        int candH = oldCellsH + nextB + nextT;
        if (candW < 32 || candW > 480 || candH < 32 || candH > 480)
            return;

        _deltaLeft = nextL;
        _deltaRight = nextR;
        _deltaBottom = nextB;
        _deltaTop = nextT;
        RefreshMapSizePreview();
    }

    private void BtnResetResizeDeltas_Click(object sender, RoutedEventArgs e)
    {
        _deltaLeft = _deltaRight = _deltaBottom = _deltaTop = 0;
        RefreshMapSizePreview();
    }

    private void TxtCameraComp_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressExtraUi) return;
        RefreshMapSizePreview();
    }

    private string ResolveObjectLabel(string rawcode)
    {
        var custom = _project.Objects.FirstOrDefault(o => string.Equals(o.Rawcode, rawcode, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(custom?.Name))
            return custom.Name;
        return rawcode;
    }

    private void LoadTechAndUpgradeTabs(MapInfo info)
    {
        _techData.Clear();
        foreach (var td in info.TechData)
        {
            string raw = WarcraftBaseDataService.IntToRawcode(td.Id);
            var vm = new TechDataVm { Rawcode = raw, Label = ResolveObjectLabel(raw) };
            for (int i = 0; i < 24; i++) vm.AffectedPlayers[i] = td.Players[i];
            _techData.Add(vm);
        }
        LstTechData.ItemsSource = _techData;
        if (_techData.Count > 0) LstTechData.SelectedIndex = 0;

        _upgradeData.Clear();
        foreach (var ud in info.UpgradeData)
        {
            string raw = WarcraftBaseDataService.IntToRawcode(ud.Id);
            var vm = new UpgradeDataVm
            {
                Rawcode = raw,
                Label = ResolveObjectLabel(raw),
                Level = ud.Level,
                Availability = ud.Availability
            };
            for (int i = 0; i < 24; i++) vm.AffectedPlayers[i] = ud.Players[i];
            _upgradeData.Add(vm);
        }
        LstUpgradeData.ItemsSource = _upgradeData;
        if (_upgradeData.Count > 0) LstUpgradeData.SelectedIndex = 0;
    }

    private void LstTechData_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstTechData.SelectedItem is not TechDataVm td)
        {
            PnlTechEditor.IsEnabled = false;
            return;
        }
        PnlTechEditor.IsEnabled = true;
        TxtSelectedTechInfo.Text = $"Objeto: {td.Display}";
        WpTechPlayers.Children.Clear();
        for (int i = 0; i < 12; i++)
        {
            int pid = i;
            var chk = new CheckBox
            {
                Content = PlayerColorLabels[pid],
                IsChecked = td.AffectedPlayers[pid],
                Width = 145,
                Margin = new Thickness(0, 3, 8, 3)
            };
            chk.Checked += (_, _) => td.AffectedPlayers[pid] = true;
            chk.Unchecked += (_, _) => td.AffectedPlayers[pid] = false;
            WpTechPlayers.Children.Add(chk);
        }
    }

    private void BtnAddTechEntry_Click(object sender, RoutedEventArgs e)
    {
        string raw = TxtNewTechRawcode.Text.Trim();
        if (raw.Length != 4)
        {
            MessageBox.Show("El rawcode debe tener exactamente 4 caracteres (ej. 'hfoo', 'AHbz', 'htow').", "Techtree", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var vm = new TechDataVm { Rawcode = raw, Label = ResolveObjectLabel(raw) };
        for (int i = 0; i < 12; i++) vm.AffectedPlayers[i] = true;
        _techData.Add(vm);
        LstTechData.SelectedItem = vm;
        if (raw[0] == 'A') ChkUseCustomAbilities.IsChecked = true;
        else ChkUseCustomTechtree.IsChecked = true;
    }

    private void BtnRemoveTechEntry_Click(object sender, RoutedEventArgs e)
    {
        if (LstTechData.SelectedItem is TechDataVm td)
            _techData.Remove(td);
    }

    private void BtnTechCheckAll_Click(object sender, RoutedEventArgs e)
    {
        if (LstTechData.SelectedItem is not TechDataVm td) return;
        for (int i = 0; i < 12; i++) td.AffectedPlayers[i] = true;
        LstTechData_SelectionChanged(LstTechData, null!);
    }

    private void BtnTechUncheckAll_Click(object sender, RoutedEventArgs e)
    {
        if (LstTechData.SelectedItem is not TechDataVm td) return;
        for (int i = 0; i < 12; i++) td.AffectedPlayers[i] = false;
        LstTechData_SelectionChanged(LstTechData, null!);
    }

    private void LstUpgradeData_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstUpgradeData.SelectedItem is not UpgradeDataVm ud)
        {
            PnlUpgradeEditor.IsEnabled = false;
            return;
        }
        _suppressExtraUi = true;
        PnlUpgradeEditor.IsEnabled = true;
        CmbUpgradeAvailability.SelectedItem = ud.Availability;
        TxtUpgradeLevel.Text = ud.Level.ToString(CultureInfo.InvariantCulture);
        WpUpgradePlayers.Children.Clear();
        for (int i = 0; i < 12; i++)
        {
            int pid = i;
            var chk = new CheckBox
            {
                Content = PlayerColorLabels[pid],
                IsChecked = ud.AffectedPlayers[pid],
                Width = 145,
                Margin = new Thickness(0, 3, 8, 3)
            };
            chk.Checked += (_, _) => ud.AffectedPlayers[pid] = true;
            chk.Unchecked += (_, _) => ud.AffectedPlayers[pid] = false;
            WpUpgradePlayers.Children.Add(chk);
        }
        _suppressExtraUi = false;
    }

    private void UpgradeField_Changed(object sender, EventArgs e)
    {
        if (_suppressExtraUi || LstUpgradeData.SelectedItem is not UpgradeDataVm ud) return;
        if (CmbUpgradeAvailability.SelectedItem is UpgradeAvailability av)
            ud.Availability = av;
        if (int.TryParse(TxtUpgradeLevel.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl))
            ud.Level = Math.Clamp(lvl, 0, 100);
    }

    private void BtnAddUpgradeEntry_Click(object sender, RoutedEventArgs e)
    {
        string raw = TxtNewUpgradeRawcode.Text.Trim();
        if (raw.Length != 4)
        {
            MessageBox.Show("El rawcode de mejora debe tener exactamente 4 caracteres (ej. 'Rhme', 'Rhar').", "Mejoras", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var vm = new UpgradeDataVm
        {
            Rawcode = raw,
            Label = ResolveObjectLabel(raw),
            Level = 0,
            Availability = UpgradeAvailability.Unavailable
        };
        for (int i = 0; i < 12; i++) vm.AffectedPlayers[i] = true;
        _upgradeData.Add(vm);
        LstUpgradeData.SelectedItem = vm;
        ChkUseCustomUpgrades.IsChecked = true;
    }

    private void BtnRemoveUpgradeEntry_Click(object sender, RoutedEventArgs e)
    {
        if (LstUpgradeData.SelectedItem is UpgradeDataVm ud)
            _upgradeData.Remove(ud);
    }

    private void LoadRandomTablesTab(MapInfo info)
    {
        _randomUnitTables.Clear();
        foreach (var rut in info.RandomUnitTables ?? Enumerable.Empty<RandomUnitTable>())
        {
            var lines = new List<string>();
            if (rut.UnitSets != null)
            {
                foreach (var set in rut.UnitSets)
                {
                    var ids = (set.UnitIds ?? Array.Empty<int>())
                        .Select(id => id == 0 ? "----" : WarcraftBaseDataService.IntToRawcode(id));
                    lines.Add($"{set.Chance}={string.Join(",", ids)}");
                }
            }
            _randomUnitTables.Add(new RandomUnitTableVm
            {
                Index = rut.Index,
                Name = rut.Name ?? $"Group {rut.Index}",
                TypesText = rut.Types != null && rut.Types.Count > 0 ? string.Join(", ", rut.Types) : "Unit",
                SetsText = string.Join(Environment.NewLine, lines)
            });
        }
        LstRandomUnitTables.ItemsSource = _randomUnitTables;
        if (_randomUnitTables.Count > 0) LstRandomUnitTables.SelectedIndex = 0;

        _randomItemTables.Clear();
        foreach (var rit in info.RandomItemTables ?? Enumerable.Empty<RandomItemTable>())
        {
            var lines = new List<string>();
            if (rit.ItemSets != null)
            {
                foreach (var set in rit.ItemSets)
                {
                    var entries = set.Items.Select(it => $"{WarcraftBaseDataService.IntToRawcode(it.ItemId)}:{it.Chance}");
                    lines.Add(string.Join(", ", entries));
                }
            }
            _randomItemTables.Add(new RandomItemTableVm
            {
                Index = rit.Index,
                Name = rit.Name ?? $"Item Table {rit.Index}",
                SetsText = string.Join(Environment.NewLine, lines)
            });
        }
        LstRandomItemTables.ItemsSource = _randomItemTables;
        if (_randomItemTables.Count > 0) LstRandomItemTables.SelectedIndex = 0;
    }

    private void LstRandomUnitTables_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstRandomUnitTables.SelectedItem is not RandomUnitTableVm vm)
        {
            PnlRandomUnitTableEdit.IsEnabled = false;
            return;
        }
        _suppressExtraUi = true;
        PnlRandomUnitTableEdit.IsEnabled = true;
        TxtRutName.Text = vm.Name;
        TxtRutTypes.Text = vm.TypesText;
        TxtRutSets.Text = vm.SetsText;
        _suppressExtraUi = false;
    }

    private void RandomUnitTable_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressExtraUi || LstRandomUnitTables.SelectedItem is not RandomUnitTableVm vm) return;
        vm.Name = TxtRutName.Text;
        vm.TypesText = TxtRutTypes.Text;
        vm.SetsText = TxtRutSets.Text;
    }

    private void BtnAddRandomUnitTable_Click(object sender, RoutedEventArgs e)
    {
        int nextIdx = _randomUnitTables.Count > 0 ? _randomUnitTables.Max(t => t.Index) + 1 : 0;
        var vm = new RandomUnitTableVm { Index = nextIdx, Name = $"Group {nextIdx}" };
        _randomUnitTables.Add(vm);
        LstRandomUnitTables.SelectedItem = vm;
    }

    private void BtnRemoveRandomUnitTable_Click(object sender, RoutedEventArgs e)
    {
        if (LstRandomUnitTables.SelectedItem is RandomUnitTableVm vm)
            _randomUnitTables.Remove(vm);
    }

    private void LstRandomItemTables_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstRandomItemTables.SelectedItem is not RandomItemTableVm vm)
        {
            PnlRandomItemTableEdit.IsEnabled = false;
            return;
        }
        _suppressExtraUi = true;
        PnlRandomItemTableEdit.IsEnabled = true;
        TxtRitName.Text = vm.Name;
        TxtRitSets.Text = vm.SetsText;
        _suppressExtraUi = false;
    }

    private void RandomItemTable_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressExtraUi || LstRandomItemTables.SelectedItem is not RandomItemTableVm vm) return;
        vm.Name = TxtRitName.Text;
        vm.SetsText = TxtRitSets.Text;
    }

    private void BtnAddRandomItemTable_Click(object sender, RoutedEventArgs e)
    {
        int nextIdx = _randomItemTables.Count > 0 ? _randomItemTables.Max(t => t.Index) + 1 : 0;
        var vm = new RandomItemTableVm { Index = nextIdx, Name = $"Item Table {nextIdx}" };
        _randomItemTables.Add(vm);
        LstRandomItemTables.SelectedItem = vm;
    }

    private void BtnRemoveRandomItemTable_Click(object sender, RoutedEventArgs e)
    {
        if (LstRandomItemTables.SelectedItem is RandomItemTableVm vm)
            _randomItemTables.Remove(vm);
    }

    private void LstForces_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstForces.SelectedItem is not ForceVm force)
        {
            PnlForceEditor.IsEnabled = false;
            return;
        }

        _suppressForceUi = true;
        PnlForceEditor.IsEnabled = true;
        TxtForceName.Text = force.Name;
        ChkForceAllied.IsChecked = force.Flags.HasFlag(ForceFlags.Allied);
        ChkForceAlliedVictory.IsChecked = force.Flags.HasFlag(ForceFlags.AlliedVictory);
        ChkForceShareVision.IsChecked = force.Flags.HasFlag(ForceFlags.ShareVision);
        ChkForceShareControl.IsChecked = force.Flags.HasFlag(ForceFlags.ShareUnitControl);
        ChkForceShareAdvControl.IsChecked = force.Flags.HasFlag(ForceFlags.ShareAdvancedUnitControl);

        WpForcePlayers.Children.Clear();
        for (int i = 0; i < 12; i++)
        {
            int pid = i;
            var p = _players[pid];
            var chk = new CheckBox
            {
                Content = $"{PlayerColorLabels[pid]} ({p.Name})",
                IsChecked = force.MemberSlots[pid],
                Width = 210,
                Margin = new Thickness(0, 3, 8, 3),
                IsEnabled = p.Controller != PlayerController.None
            };
            chk.Checked += (_, _) => AssignPlayerToForce(pid, force);
            chk.Unchecked += (_, _) => force.MemberSlots[pid] = false;
            WpForcePlayers.Children.Add(chk);
        }

        _suppressForceUi = false;
    }

    private void AssignPlayerToForce(int pid, ForceVm targetForce)
    {
        if (_suppressForceUi) return;
        foreach (var f in _forces)
            f.MemberSlots[pid] = ReferenceEquals(f, targetForce);
    }

    private void TxtForceName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressForceUi || LstForces.SelectedItem is not ForceVm force) return;
        force.Name = TxtForceName.Text;
    }

    private void ForceFlag_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressForceUi || LstForces.SelectedItem is not ForceVm force) return;
        ForceFlags flags = 0;
        if (ChkForceAllied.IsChecked == true) flags |= ForceFlags.Allied;
        if (ChkForceAlliedVictory.IsChecked == true) flags |= ForceFlags.AlliedVictory;
        if (ChkForceShareVision.IsChecked == true) flags |= ForceFlags.ShareVision;
        if (ChkForceShareControl.IsChecked == true) flags |= ForceFlags.ShareUnitControl;
        if (ChkForceShareAdvControl.IsChecked == true) flags |= ForceFlags.ShareAdvancedUnitControl;
        force.Flags = flags;
    }

    private void BtnAddForce_Click(object sender, RoutedEventArgs e)
    {
        var f = new ForceVm { Name = $"Force {_forces.Count + 1}" };
        _forces.Add(f);
        LstForces.SelectedItem = f;
    }

    private void BtnRemoveForce_Click(object sender, RoutedEventArgs e)
    {
        if (LstForces.SelectedItem is not ForceVm f || _forces.Count <= 1)
            return;
        _forces.Remove(f);
        if (_forces.Count > 0) LstForces.SelectedIndex = 0;
    }

    private void BtnPickLoadingModel_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ModelPickerWindow(_blpService, _project, TxtLoadingPath.Text, "Modelo Pantalla de Carga")
        {
            Owner = this
        };
        if (picker.ShowDialog() == true && !string.IsNullOrWhiteSpace(picker.SelectedModelPath))
        {
            TxtLoadingPath.Text = picker.SelectedModelPath;
        }
    }

    private void BtnPreviewLoadingScreen_Click(object sender, RoutedEventArgs e)
    {
        var preview = new LoadingScreenPreviewWindow(
            _project,
            _blpService,
            overridePath: TxtLoadingPath.Text,
            overrideTitle: TxtLoadingTitle.Text,
            overrideSubtitle: TxtLoadingSubtitle.Text,
            overrideBody: TxtLoadingText.Text)
        {
            Owner = this
        };
        preview.ShowDialog();
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        var info = EnsureMapInfo();

        info.MapName = TxtMapName.Text.Trim();
        info.MapAuthor = TxtMapAuthor.Text.Trim();
        info.RecommendedPlayers = TxtSuggestedPlayers.Text.Trim();
        info.MapDescription = TxtMapDescription.Text;

        info.LoadingScreenPath = TxtLoadingPath.Text.Trim();
        info.LoadingScreenTitle = TxtLoadingTitle.Text.Trim();
        info.LoadingScreenSubtitle = TxtLoadingSubtitle.Text.Trim();
        info.LoadingScreenText = TxtLoadingText.Text;

        if (CmbTileset.SelectedItem is Tileset ts)
            info.Tileset = ts;

        var flags = info.MapFlags;
        SetFlag(ref flags, MapFlags.MaskedAreasArePartiallyVisible, ChkMaskPartiallyVisible.IsChecked == true);
        SetFlag(ref flags, MapFlags.HideMinimapInPreviewScreens, ChkHideMinimap.IsChecked == true);
        SetFlag(ref flags, MapFlags.UseCustomForces, ChkUseCustomForces.IsChecked == true);
        SetFlag(ref flags, MapFlags.FixedPlayerSettingsForCustomForces, ChkFixedPlayerSettings.IsChecked == true);
        SetFlag(ref flags, MapFlags.ShowWaterWavesOnCliffShores, ChkWavesCliff.IsChecked == true);
        SetFlag(ref flags, MapFlags.ShowWaterWavesOnRollingShores, ChkWavesRolling.IsChecked == true);
        SetFlag(ref flags, MapFlags.UseItemClassificationSystem, ChkUseItemClassification.IsChecked == true);
        SetFlag(ref flags, MapFlags.UseCustomTechtree, ChkUseCustomTechtree.IsChecked == true);
        SetFlag(ref flags, MapFlags.UseCustomAbilities, ChkUseCustomAbilities.IsChecked == true);
        SetFlag(ref flags, MapFlags.UseCustomUpgrades, ChkUseCustomUpgrades.IsChecked == true);
        SetFlag(ref flags, MapFlags.HasTerrainFog, ChkHasTerrainFog.IsChecked == true);
        info.MapFlags = flags;

        if (CmbWeather.SelectedItem is WeatherType wt)
            info.GlobalWeather = wt;
        if (CmbFogStyle.SelectedItem is FogStyle fs)
            info.FogStyle = fs;

        if (float.TryParse(TxtFogStart.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fStart))
            info.FogStartZ = fStart;
        if (float.TryParse(TxtFogEnd.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fEnd))
            info.FogEndZ = fEnd;
        if (float.TryParse(TxtFogDensity.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fDens))
            info.FogDensity = fDens;

        info.FogColor = ParseColor3Or4(TxtFogColorRgb.Text, info.FogColor);
        info.WaterTintingColor = ParseColor3Or4(TxtWaterColorRgba.Text, info.WaterTintingColor);

        // Save Players back to MapInfo
        info.Players.Clear();
        foreach (var pv in _players.Where(p => p.Controller != PlayerController.None))
        {
            var pFlags = (PlayerFlags)0;
            if (pv.FixedStartLocation) pFlags |= PlayerFlags.FixedStartPosition;
            if (pv.Race == PlayerRace.Selectable) pFlags |= PlayerFlags.RaceSelectable;

            info.Players.Add(new PlayerData
            {
                Id = pv.Id,
                Name = pv.Name,
                Controller = pv.Controller,
                Race = pv.Race,
                Flags = pFlags,
                StartPosition = new Vector2(pv.StartX, pv.StartY),
                AllyLowPriorityFlags = new Bitmask32(0),
                AllyHighPriorityFlags = new Bitmask32(0),
                EnemyLowPriorityFlags = new Bitmask32(0),
                EnemyHighPriorityFlags = new Bitmask32(0)
            });
        }

        // Save Forces back to MapInfo
        info.Forces.Clear();
        foreach (var fv in _forces)
        {
            info.Forces.Add(new ForceData
            {
                Name = fv.Name,
                Flags = fv.Flags,
                Players = new Bitmask32(fv.MemberSlots)
            });
        }

        // Save TechData back to MapInfo
        info.TechData.Clear();
        foreach (var td in _techData)
        {
            if (string.IsNullOrWhiteSpace(td.Rawcode) || td.Rawcode.Trim().Length != 4) continue;
            info.TechData.Add(new TechData
            {
                Id = WarcraftBaseDataService.RawcodeToInt(td.Rawcode.Trim()),
                Players = new Bitmask32(td.AffectedPlayers)
            });
        }

        // Save UpgradeData back to MapInfo
        info.UpgradeData.Clear();
        foreach (var ud in _upgradeData)
        {
            if (string.IsNullOrWhiteSpace(ud.Rawcode) || ud.Rawcode.Trim().Length != 4) continue;
            info.UpgradeData.Add(new UpgradeData
            {
                Id = WarcraftBaseDataService.RawcodeToInt(ud.Rawcode.Trim()),
                Level = Math.Clamp(ud.Level, 0, 100),
                Availability = ud.Availability,
                Players = new Bitmask32(ud.AffectedPlayers)
            });
        }

        // Save RandomUnitTables back to MapInfo
        if (info.RandomUnitTables != null)
        {
            info.RandomUnitTables.Clear();
            for (int idx = 0; idx < _randomUnitTables.Count; idx++)
            {
                var vm = _randomUnitTables[idx];
                var types = vm.TypesText
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => Enum.TryParse<WidgetType>(s, true, out var wt) ? wt : WidgetType.Unit)
                    .ToList();
                if (types.Count == 0) types.Add(WidgetType.Unit);

                var rut = new RandomUnitTable
                {
                    Index = idx,
                    Name = string.IsNullOrWhiteSpace(vm.Name) ? $"Group {idx}" : vm.Name.Trim(),
                    Types = new List<WidgetType>(types),
                    UnitSets = new List<RandomUnitSet>()
                };

                var lines = vm.SetsText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var line in lines)
                {
                    var eq = line.Split('=', 2);
                    if (eq.Length != 2) continue;
                    int chance = int.TryParse(eq[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch)
                        ? Math.Clamp(ch, 0, 100)
                        : 100;
                    var rawCols = eq[1].Split(',', StringSplitOptions.TrimEntries);
                    var unitIds = new int[types.Count];
                    for (int c = 0; c < types.Count; c++)
                    {
                        string code = c < rawCols.Length ? rawCols[c] : string.Empty;
                        unitIds[c] = code.Length == 4 && code != "----"
                            ? WarcraftBaseDataService.RawcodeToInt(code)
                            : 0;
                    }
                    rut.UnitSets.Add(new RandomUnitSet { Chance = chance, UnitIds = unitIds });
                }
                info.RandomUnitTables.Add(rut);
            }
        }

        // Save RandomItemTables back to MapInfo
        if (info.RandomItemTables != null)
        {
            info.RandomItemTables.Clear();
            for (int idx = 0; idx < _randomItemTables.Count; idx++)
            {
                var vm = _randomItemTables[idx];
                var rit = new RandomItemTable
                {
                    Index = idx,
                    Name = string.IsNullOrWhiteSpace(vm.Name) ? $"Item Table {idx}" : vm.Name.Trim(),
                    ItemSets = new List<RandomItemSet>()
                };
                var lines = vm.SetsText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var line in lines)
                {
                    var set = new RandomItemSet();
                    var pairs = line.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var pair in pairs)
                    {
                        var kv = pair.Split(':', StringSplitOptions.TrimEntries);
                        if (kv.Length >= 1 && kv[0].Length == 4)
                        {
                            int chance = kv.Length >= 2 && int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ch)
                                ? Math.Clamp(ch, 0, 100)
                                : 100;
                            set.Items.Add(new RandomItemSetItem
                            {
                                ItemId = WarcraftBaseDataService.RawcodeToInt(kv[0]),
                                Chance = chance
                            });
                        }
                    }
                    if (set.Items.Count > 0)
                        rit.ItemSets.Add(set);
                }
                info.RandomItemTables.Add(rit);
            }
        }

        // Apply Map Size & Camera Bounds
        int compL = int.TryParse(TxtCompLeft.Text.Trim(), out var parsedL) ? parsedL : 6;
        int compR = int.TryParse(TxtCompRight.Text.Trim(), out var parsedR) ? parsedR : 6;
        int compB = int.TryParse(TxtCompBottom.Text.Trim(), out var parsedB) ? parsedB : 4;
        int compT = int.TryParse(TxtCompTop.Text.Trim(), out var parsedT) ? parsedT : 4;

        bool doResize = ChkModifyMapBounds.IsChecked == true &&
                        (_deltaLeft != 0 || _deltaRight != 0 || _deltaBottom != 0 || _deltaTop != 0);
        if (doResize)
        {
            try
            {
                TerrainOperationsService.ResizeMapTerrain(
                    _project, _deltaLeft, _deltaRight, _deltaBottom, _deltaTop,
                    compL, compR, compB, compT);
                TerrainWasResized = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"No se pudo redimensionar el mapa: {ex.Message}", "Tamaño del Mapa", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
        else
        {
            TerrainOperationsService.UpdateCameraBounds(_project, compL, compR, compB, compT);
        }

        _project.MapName = info.MapName;
        _project.MapAuthor = info.MapAuthor;
        _project.MapDescription = info.MapDescription;
        _project.SuggestedPlayers = info.RecommendedPlayers;
        _project.HasScenarioEdits = true;

        _onApplied();
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static void SetFlag(ref MapFlags flags, MapFlags flag, bool enabled)
    {
        if (enabled) flags |= flag;
        else flags &= ~flag;
    }

    private static System.Drawing.Color ParseColor3Or4(string text, System.Drawing.Color fallback)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 3 &&
            int.TryParse(parts[0], out int r) &&
            int.TryParse(parts[1], out int g) &&
            int.TryParse(parts[2], out int b))
        {
            int a = parts.Length >= 4 && int.TryParse(parts[3], out int parsedA) ? parsedA : fallback.A;
            return System.Drawing.Color.FromArgb(
                Math.Clamp(a, 0, 255),
                Math.Clamp(r, 0, 255),
                Math.Clamp(g, 0, 255),
                Math.Clamp(b, 0, 255));
        }
        return fallback;
    }
}
