using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class AiEditorWindow : Window
{
    private MapProject? _project;
    private readonly WarcraftBaseDataService? _baseData;
    private W3AiData _ai;

    public Action? EmbeddedCloseHandler { get; set; }
    public event Action? AiProjectUpdated;

    public AiEditorWindow(MapProject? project, WarcraftBaseDataService? baseData)
    {
        InitializeComponent();
        _project = project;
        _baseData = baseData;
        _ai = project?.AiData ?? AiEditorService.CreateRacePreset("Human");
        LoadModelIntoUi();
    }

    public void SetProject(MapProject? project)
    {
        _project = project;
        if (project?.AiData != null)
        {
            _ai = project.AiData;
            LoadModelIntoUi();
        }
    }

    private void LoadModelIntoUi()
    {
        TxtAiName.Text = _ai.Name;
        for (int i = 0; i < CmbAiRace.Items.Count; i++)
        {
            if (CmbAiRace.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), _ai.Race, StringComparison.OrdinalIgnoreCase))
            {
                CmbAiRace.SelectedIndex = i;
                break;
            }
        }

        ChkAiMelee.IsChecked = _ai.Options.HasFlag(W3AiOptions.Melee);
        ChkAiDefendUsers.IsChecked = _ai.Options.HasFlag(W3AiOptions.DefendUsers);
        ChkAiRandomPaths.IsChecked = _ai.Options.HasFlag(W3AiOptions.RandomPaths);
        ChkAiTargetHeroes.IsChecked = _ai.Options.HasFlag(W3AiOptions.TargetHeroes);
        ChkAiRepair.IsChecked = _ai.Options.HasFlag(W3AiOptions.RepairStructures);
        ChkAiHeroesFlee.IsChecked = _ai.Options.HasFlag(W3AiOptions.HeroesFlee);
        ChkAiUnitsFlee.IsChecked = _ai.Options.HasFlag(W3AiOptions.UnitsFlee);
        ChkAiGroupsFlee.IsChecked = _ai.Options.HasFlag(W3AiOptions.GroupsFlee);
        ChkAiNoMercy.IsChecked = _ai.Options.HasFlag(W3AiOptions.HaveNoMercy);
        ChkAiIgnoreInjured.IsChecked = _ai.Options.HasFlag(W3AiOptions.IgnoreInjured);
        ChkAiTakeItems.IsChecked = _ai.Options.HasFlag(W3AiOptions.TakeItems);
        ChkAiBuyItems.IsChecked = _ai.Options.HasFlag(W3AiOptions.BuyItems);
        ChkAiSlowHarvest.IsChecked = _ai.Options.HasFlag(W3AiOptions.SlowHarvesting);
        ChkAiSmartArtillery.IsChecked = _ai.Options.HasFlag(W3AiOptions.SmartArtillery);

        TxtAiBaseBldg.Text = _ai.BaseBuilding;
        TxtAiMineBldg.Text = _ai.MineBuilding;
        TxtAiGoldWorker.Text = _ai.GoldWorker;
        TxtAiWoodWorker.Text = _ai.LumberWorker;
        TxtAiGoldCount.Text = _ai.GoldWorkersPerTown.ToString(CultureInfo.InvariantCulture);
        TxtAiWoodCount.Text = _ai.LumberWorkersPerTown.ToString(CultureInfo.InvariantCulture);

        TxtHero1Raw.Text = _ai.Hero1Rawcode;
        TxtHero2Raw.Text = _ai.Hero2Rawcode;
        TxtHero3Raw.Text = _ai.Hero3Rawcode;
        TxtHero1Skills.Text = string.Join(",", _ai.Hero1Skills);
        TxtHero2Skills.Text = string.Join(",", _ai.Hero2Skills);
        TxtHero3Skills.Text = string.Join(",", _ai.Hero3Skills);

        RefreshTables();
        TxtGeneratedAiCode.Text = AiEditorService.GenerateCommonAiScript(_ai);
    }

    private void PullUiIntoModel()
    {
        _ai.Name = string.IsNullOrWhiteSpace(TxtAiName.Text) ? "IA Personalizada" : TxtAiName.Text.Trim();
        _ai.Race = (CmbAiRace.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Human";

        var opts = W3AiOptions.None;
        if (ChkAiMelee.IsChecked == true) opts |= W3AiOptions.Melee;
        if (ChkAiDefendUsers.IsChecked == true) opts |= W3AiOptions.DefendUsers;
        if (ChkAiRandomPaths.IsChecked == true) opts |= W3AiOptions.RandomPaths;
        if (ChkAiTargetHeroes.IsChecked == true) opts |= W3AiOptions.TargetHeroes;
        if (ChkAiRepair.IsChecked == true) opts |= W3AiOptions.RepairStructures;
        if (ChkAiHeroesFlee.IsChecked == true) opts |= W3AiOptions.HeroesFlee;
        if (ChkAiUnitsFlee.IsChecked == true) opts |= W3AiOptions.UnitsFlee;
        if (ChkAiGroupsFlee.IsChecked == true) opts |= W3AiOptions.GroupsFlee;
        if (ChkAiNoMercy.IsChecked == true) opts |= W3AiOptions.HaveNoMercy;
        if (ChkAiIgnoreInjured.IsChecked == true) opts |= W3AiOptions.IgnoreInjured;
        if (ChkAiTakeItems.IsChecked == true) opts |= W3AiOptions.TakeItems;
        if (ChkAiBuyItems.IsChecked == true) opts |= W3AiOptions.BuyItems;
        if (ChkAiSlowHarvest.IsChecked == true) opts |= W3AiOptions.SlowHarvesting;
        if (ChkAiSmartArtillery.IsChecked == true) opts |= W3AiOptions.SmartArtillery;
        _ai.Options = opts;

        _ai.BaseBuilding = TxtAiBaseBldg.Text.Trim();
        _ai.MineBuilding = TxtAiMineBldg.Text.Trim();
        _ai.GoldWorker = TxtAiGoldWorker.Text.Trim();
        _ai.LumberWorker = TxtAiWoodWorker.Text.Trim();
        if (int.TryParse(TxtAiGoldCount.Text.Trim(), out int gw)) _ai.GoldWorkersPerTown = Math.Clamp(gw, 0, 30);
        if (int.TryParse(TxtAiWoodCount.Text.Trim(), out int ww)) _ai.LumberWorkersPerTown = Math.Clamp(ww, 0, 30);

        _ai.Hero1Rawcode = TxtHero1Raw.Text.Trim();
        _ai.Hero2Rawcode = TxtHero2Raw.Text.Trim();
        _ai.Hero3Rawcode = TxtHero3Raw.Text.Trim();
        _ai.Hero1Skills = ParseCsvCodes(TxtHero1Skills.Text);
        _ai.Hero2Skills = ParseCsvCodes(TxtHero2Skills.Text);
        _ai.Hero3Skills = ParseCsvCodes(TxtHero3Skills.Text);
    }

    private static List<string> ParseCsvCodes(string? csv) =>
        (csv ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(s => s.Length == 4)
        .ToList();

    private void RefreshTables()
    {
        GridBuildOrder.ItemsSource = null;
        GridBuildOrder.ItemsSource = _ai.BuildPriorities;

        int prevGrp = LstAttackGroups.SelectedIndex;
        LstAttackGroups.ItemsSource = null;
        LstAttackGroups.ItemsSource = _ai.AttackGroups;
        if (_ai.AttackGroups.Count > 0)
            LstAttackGroups.SelectedIndex = Math.Clamp(prevGrp < 0 ? 0 : prevGrp, 0, _ai.AttackGroups.Count - 1);
        else
            GridGroupUnits.ItemsSource = null;

        GridAttackWaves.ItemsSource = null;
        GridAttackWaves.ItemsSource = _ai.AttackWaves;
    }

    private void TabsAi_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.Source, TabsAi)) return;
        if (TabsAi.SelectedIndex == 3)
        {
            PullUiIntoModel();
            TxtGeneratedAiCode.Text = AiEditorService.GenerateCommonAiScript(_ai);
        }
    }

    private void BtnApplyRacePreset_Click(object sender, RoutedEventArgs e)
    {
        string race = (CmbAiRace.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Human";
        _ai = AiEditorService.CreateRacePreset(race);
        LoadModelIntoUi();
        TxtAiStatus.Text = $"⚡ Cargada plantilla completa de construcción, héroes y oleadas para '{race}'.";
    }

    private void BtnAddBuildEntry_Click(object sender, RoutedEventArgs e)
    {
        string raw = TxtBuildRaw.Text.Trim();
        if (raw.Length != 4) return;
        string kind = (CmbBuildKind.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unit";
        string name = !string.IsNullOrWhiteSpace(TxtBuildName.Text)
            ? TxtBuildName.Text.Trim()
            : (_baseData?.GetBaseObject(raw)?.Name ?? raw);
        int qty = int.TryParse(TxtBuildQty.Text.Trim(), out int q) ? Math.Max(1, q) : 1;

        _ai.BuildPriorities.Add(new W3AiBuildEntry { EntryKind = kind, Rawcode = raw, Name = name, Quantity = qty });
        RefreshTables();
    }

    private void BtnMoveBuildUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = GridBuildOrder.SelectedIndex;
        if (idx <= 0) return;
        (_ai.BuildPriorities[idx - 1], _ai.BuildPriorities[idx]) = (_ai.BuildPriorities[idx], _ai.BuildPriorities[idx - 1]);
        RefreshTables();
        GridBuildOrder.SelectedIndex = idx - 1;
    }

    private void BtnMoveBuildDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = GridBuildOrder.SelectedIndex;
        if (idx < 0 || idx >= _ai.BuildPriorities.Count - 1) return;
        (_ai.BuildPriorities[idx + 1], _ai.BuildPriorities[idx]) = (_ai.BuildPriorities[idx], _ai.BuildPriorities[idx + 1]);
        RefreshTables();
        GridBuildOrder.SelectedIndex = idx + 1;
    }

    private void BtnRemoveBuildEntry_Click(object sender, RoutedEventArgs e)
    {
        if (GridBuildOrder.SelectedItem is W3AiBuildEntry item)
        {
            _ai.BuildPriorities.Remove(item);
            RefreshTables();
        }
    }

    private void LstAttackGroups_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstAttackGroups.SelectedItem is W3AiAttackGroup grp)
        {
            GridGroupUnits.ItemsSource = null;
            GridGroupUnits.ItemsSource = grp.Units;
        }
    }

    private void BtnAddAttackGroup_Click(object sender, RoutedEventArgs e)
    {
        _ai.AttackGroups.Add(new W3AiAttackGroup { Name = $"Grupo {_ai.AttackGroups.Count + 1}" });
        RefreshTables();
        LstAttackGroups.SelectedIndex = _ai.AttackGroups.Count - 1;
    }

    private void BtnRemoveAttackGroup_Click(object sender, RoutedEventArgs e)
    {
        if (LstAttackGroups.SelectedItem is W3AiAttackGroup grp)
        {
            _ai.AttackGroups.Remove(grp);
            RefreshTables();
        }
    }

    private void BtnAddUnitToGroup_Click(object sender, RoutedEventArgs e)
    {
        if (LstAttackGroups.SelectedItem is not W3AiAttackGroup grp) return;
        string raw = TxtAtkUnitRaw.Text.Trim();
        if (raw.Length != 4) return;

        grp.Units.Add(new W3AiAttackUnit
        {
            Rawcode = raw,
            Name = _baseData?.GetBaseObject(raw)?.Name ?? raw,
            EasyCount = int.TryParse(TxtAtkEasy.Text, out int ez) ? Math.Max(0, ez) : 2,
            NormalCount = int.TryParse(TxtAtkNorm.Text, out int nm) ? Math.Max(0, nm) : 4,
            InsaneCount = int.TryParse(TxtAtkInsane.Text, out int ins) ? Math.Max(0, ins) : 6
        });
        LstAttackGroups_SelectionChanged(sender, null!);
    }

    private void BtnRemoveUnitFromGroup_Click(object sender, RoutedEventArgs e)
    {
        if (LstAttackGroups.SelectedItem is W3AiAttackGroup grp && GridGroupUnits.SelectedItem is W3AiAttackUnit u)
        {
            grp.Units.Remove(u);
            LstAttackGroups_SelectionChanged(sender, null!);
        }
    }

    private void BtnAddWave_Click(object sender, RoutedEventArgs e)
    {
        _ai.AttackWaves.Add(new W3AiAttackWave
        {
            GroupIndex = int.TryParse(TxtWaveGrpIdx.Text, out int gi) ? Math.Max(0, gi) : 0,
            DelaySeconds = int.TryParse(TxtWaveDelay.Text, out int dl) ? Math.Max(5, dl) : 150,
            Repeats = int.TryParse(TxtWaveRepeats.Text, out int rp) ? Math.Max(0, rp) : 0
        });
        RefreshTables();
    }

    private void BtnRemoveWave_Click(object sender, RoutedEventArgs e)
    {
        if (GridAttackWaves.SelectedItem is W3AiAttackWave w)
        {
            _ai.AttackWaves.Remove(w);
            RefreshTables();
        }
    }

    private void BtnLoadWaiFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Abrir Archivo de IA (.wai)",
            Filter = "Warcraft III AI Data (*.wai)|*.wai|Todos los archivos (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        using var fs = File.OpenRead(dlg.FileName);
        _ai = AiEditorService.ReadWai(fs);
        LoadModelIntoUi();
        TxtAiStatus.Text = $"📂 Cargado archivo '{Path.GetFileName(dlg.FileName)}'.";
    }

    private void BtnSaveWaiFile_Click(object sender, RoutedEventArgs e)
    {
        PullUiIntoModel();
        var dlg = new SaveFileDialog
        {
            Title = "Guardar Proyecto de IA (.wai)",
            Filter = "Warcraft III AI Data (*.wai)|*.wai|Script JASS AI (*.ai)|*.ai",
            FileName = $"{_ai.Name}.wai"
        };
        if (dlg.ShowDialog(this) != true) return;

        if (dlg.FileName.EndsWith(".ai", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(dlg.FileName, AiEditorService.GenerateCommonAiScript(_ai));
        else
            File.WriteAllBytes(dlg.FileName, AiEditorService.WriteWai(_ai));

        TxtAiStatus.Text = $"💾 Guardado en '{dlg.FileName}'.";
    }

    private void BtnCopyAiScript_Click(object sender, RoutedEventArgs e)
    {
        PullUiIntoModel();
        string code = AiEditorService.GenerateCommonAiScript(_ai);
        TxtGeneratedAiCode.Text = code;
        Clipboard.SetText(code);
        TxtAiStatus.Text = "📋 Script common.ai copiado al portapapeles.";
    }

    private void BtnCompileAndInjectToMap_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null)
        {
            MessageBox.Show(this, "Abre o crea un mapa primero para inyectar el script .ai y war3map.wai.", "Editor de IA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PullUiIntoModel();
        var (mpqPath, jassCall) = AiEditorService.CompileAndImportAiIntoProject(_project, _ai);
        TxtGeneratedAiCode.Text = AiEditorService.GenerateCommonAiScript(_ai);
        Clipboard.SetText(jassCall);
        AiProjectUpdated?.Invoke();
        TxtAiStatus.Text = $"🚀 Inyectado '{mpqPath}' + war3map.wai. Llamada copiada al portapapeles: {jassCall}";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (EmbeddedCloseHandler != null)
            EmbeddedCloseHandler();
        else
            Close();
    }
}
