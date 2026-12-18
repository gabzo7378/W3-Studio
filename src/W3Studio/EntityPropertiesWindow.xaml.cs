using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class EntityPropertiesWindow : Window
{
    private sealed class WaygateRegionOption
    {
        public int RegionId { get; init; }
        public string Label { get; init; } = string.Empty;
        public override string ToString() => Label;
    }

    private sealed class AbilityDisplayItem
    {
        public ImageSource? Icon { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
    }

    private sealed class DropSetViewModel
    {
        public int Index { get; init; }
        public List<W3UnitItemDrop> Items { get; init; } = new();
        public override string ToString() => $"Set {Index + 1} ({Items.Count} ítems)";
    }

    private sealed class DropEntryViewModel
    {
        public W3UnitItemDrop Drop { get; init; } = null!;
        public string Display { get; init; } = string.Empty;
        public override string ToString() => Display;
    }

    private readonly MapProject _project;
    private readonly WarcraftBaseDataService? _baseData;
    private readonly BlpIconService? _blpService;
    private readonly object _entity;
    private readonly List<List<W3UnitItemDrop>> _workingSets = new();

    private EntityArchetypeInfo? _archetype;
    private int _originalUnitHp = -1;
    private int _originalUnitMp = -1;
    private bool _isInitializing = true;

    public bool ChangesApplied { get; private set; }

    public EntityPropertiesWindow(
        MapProject project,
        WarcraftBaseDataService? baseData,
        object entity,
        IEnumerable<PlayerOwnerOption> owners,
        BlpIconService? blpService = null)
    {
        InitializeComponent();
        _project = project;
        _baseData = baseData;
        _blpService = blpService;
        _entity = entity;

        CmbOwner.ItemsSource = owners.ToList();
        PopulateFromEntity();
        _isInitializing = false;
    }

    private void PopulateFromEntity()
    {
        if (_entity is W3PlacedUnit u)
        {
            _archetype = EntityArchetypeHelper.Analyze(u, _project, _baseData);
            _originalUnitHp = u.HP;
            _originalUnitMp = u.MP;

            var displayName = !string.IsNullOrWhiteSpace(u.Name)
                ? u.Name
                : (_archetype.BaseMetadata?.Name ?? u.Rawcode);

            Title = _archetype.IsItem ? "Propiedades de Objeto" : "Propiedades de Unidad";
            TxtEntityTitle.Text = _archetype.IsItem ? displayName : $"{displayName} ({u.CreationNumber})";
            TxtEntitySubtitle.Text = $"{u.JassVariableName}  |  ID: {u.Rawcode}";

            if (_archetype.HeaderLevel > 0)
            {
                TxtEntityLevel.Text = $"Nivel: {_archetype.HeaderLevel}";
                TxtEntityLevel.Visibility = Visibility.Visible;
            }
            else
            {
                TxtEntityLevel.Visibility = Visibility.Collapsed;
            }

            if (_blpService != null && !string.IsNullOrWhiteSpace(_archetype.IconPath))
            {
                ImgEntityIcon.Source = _blpService.GetIcon(_archetype.IconPath, _project);
            }

            TxtPosX.Text = u.X.ToString("0.##", CultureInfo.InvariantCulture);
            TxtPosY.Text = u.Y.ToString("0.##", CultureInfo.InvariantCulture);
            TxtPosZ.Text = u.Z.ToString("0.##", CultureInfo.InvariantCulture);
            float syU = u.ScaleY > 0 ? u.ScaleY : u.Scale;
            float szU = u.ScaleZ > 0 ? u.ScaleZ : u.Scale;
            bool uniU = MathF.Abs(u.Scale - syU) < 0.001f && MathF.Abs(u.Scale - szU) < 0.001f;
            ChkUniformScale.IsChecked = uniU;
            TxtScale.Text = u.Scale.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleY.Text = syU.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleZ.Text = szU.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleY.IsEnabled = !uniU;
            TxtScaleZ.IsEnabled = !uniU;
            TxtAngle.Text = u.AngleDegrees.ToString("0.##", CultureInfo.InvariantCulture);

            if (_archetype.IsItem)
            {
                TabGeneral.Visibility = Visibility.Collapsed;
                TabAbilities.Visibility = Visibility.Collapsed;
                TabInventory.Visibility = Visibility.Collapsed;
                TabItemDrops.Visibility = Visibility.Collapsed;
                TabDescription.Visibility = Visibility.Visible;

                TxtItemDescription.Text = string.IsNullOrWhiteSpace(_archetype.DescriptionText)
                    ? $"{displayName} (Sin descripción adicional disponible en los datos base del mapa)."
                    : _archetype.DescriptionText;

                MainTabs.SelectedItem = TabDescription;
                return;
            }

            // Unidad / Héroe / Edificio / Mina
            TabDescription.Visibility = Visibility.Collapsed;
            TabGeneral.Visibility = Visibility.Visible;
            TabAbilities.Visibility = Visibility.Visible;
            TabItemDrops.Visibility = Visibility.Visible;
            bool hasInventory = _archetype.IsHero ||
                                u.InventoryItems.Count > 0 ||
                                _archetype.AbilityRawcodes.Any(a =>
                                    a.Equals("AInv", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("Aion", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("Aihn", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("Aien", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("Aiun", StringComparison.OrdinalIgnoreCase));
            TabInventory.Visibility = hasInventory ? Visibility.Visible : Visibility.Collapsed;
            MainTabs.SelectedItem = TabGeneral;

            foreach (PlayerOwnerOption opt in CmbOwner.Items)
            {
                if (opt.PlayerId == u.PlayerId)
                {
                    CmbOwner.SelectedItem = opt;
                    break;
                }
            }

            PopulateAbilitiesTab();
            PopulateInventoryTab(u);
            PopulateDropSets(u);
            PopulateRandomUnit(u);
            ExpRandomUnit.Visibility = Visibility.Visible;

            PnlDoodadStats.Visibility = Visibility.Collapsed;
            PnlUnitOwner.Visibility = Visibility.Visible;

            if (_archetype.IsGoldMine)
            {
                PnlFacingRow.Visibility = Visibility.Collapsed;
                PnlGoldRow.Visibility = Visibility.Visible;
                PnlWaygateRow.Visibility = Visibility.Collapsed;
                GrdUnitStats.Visibility = Visibility.Collapsed;
                PnlTargetAcqRow.Visibility = Visibility.Collapsed;
                TxtGoldAmount.Text = u.GoldAmount.ToString(CultureInfo.InvariantCulture);
                return;
            }

            if (_archetype.IsBuilding && _archetype.IsInvulnerable)
            {
                PnlFacingRow.Visibility = Visibility.Collapsed;
                PnlGoldRow.Visibility = Visibility.Collapsed;
                GrdUnitStats.Visibility = Visibility.Collapsed;
                PnlTargetAcqRow.Visibility = Visibility.Collapsed;
                PopulateWaygateCombo(u);
                PnlWaygateRow.Visibility = _archetype.IsWaygate ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            PnlGoldRow.Visibility = Visibility.Collapsed;
            PopulateWaygateCombo(u);
            PnlWaygateRow.Visibility = _archetype.IsWaygate ? Visibility.Visible : Visibility.Collapsed;

            GrdUnitStats.Visibility = Visibility.Visible;
            PnlUnitHpRow.Visibility = Visibility.Visible;

            var displayedHp = u.HP < 0 ? 100 : u.HP;
            TxtUnitHp.Text = displayedHp.ToString(CultureInfo.InvariantCulture);
            TxtUnitHpOf.Text = $" de {_archetype.BaseHp}";

            var showMana = _archetype.IsHero || _archetype.BaseMp > 0 || u.MP >= 0;
            PnlUnitMpRow.Visibility = showMana ? Visibility.Visible : Visibility.Collapsed;
            if (showMana)
            {
                var displayedMp = u.MP < 0 ? _archetype.BaseMp : u.MP;
                TxtUnitMp.Text = displayedMp.ToString(CultureInfo.InvariantCulture);
                TxtUnitMpOf.Text = $" de {_archetype.BaseMp}";
            }

            if (_archetype.IsBuilding)
            {
                // Torre o edificio destructible con combate: sin Facing ni Adquisición ni Atributos
                PnlFacingRow.Visibility = Visibility.Collapsed;
                PnlHeroLevelRow.Visibility = Visibility.Collapsed;
                PnlHeroAttrsCol.Visibility = Visibility.Collapsed;
                PnlTargetAcqRow.Visibility = Visibility.Collapsed;
            }
            else
            {
                // Unidad normal / Creep / Héroe
                PnlFacingRow.Visibility = Visibility.Visible;
                PnlTargetAcqRow.Visibility = Visibility.Visible;

                if (u.TargetAcquisition == -2f || Math.Abs(u.TargetAcquisition - 200f) < 0.01f)
                {
                    RadAcqCamp.IsChecked = true;
                    TxtTargetAcqCustom.IsEnabled = false;
                }
                else if (u.TargetAcquisition < 0f || Math.Abs(u.TargetAcquisition - 500f) < 0.01f)
                {
                    RadAcqNormal.IsChecked = true;
                    TxtTargetAcqCustom.IsEnabled = false;
                }
                else
                {
                    RadAcqCustom.IsChecked = true;
                    TxtTargetAcqCustom.IsEnabled = true;
                    TxtTargetAcqCustom.Text = u.TargetAcquisition.ToString("0.##", CultureInfo.InvariantCulture);
                }

                if (_archetype.IsHero)
                {
                    ChkUseDefaultAttrs.Visibility = Visibility.Visible;
                    PnlHeroLevelRow.Visibility = Visibility.Visible;
                    PnlHeroAttrsCol.Visibility = Visibility.Visible;

                    TxtHeroLevel.Text = Math.Max(1, u.Level).ToString(CultureInfo.InvariantCulture);
                    var useDefault = u.HeroStrength <= 0 && u.HeroAgility <= 0 && u.HeroIntelligence <= 0;
                    ChkUseDefaultAttrs.IsChecked = useDefault;

                    TxtHeroStr.Text = (useDefault ? _archetype.BaseStr : u.HeroStrength).ToString(CultureInfo.InvariantCulture);
                    TxtHeroAgi.Text = (useDefault ? _archetype.BaseAgi : u.HeroAgility).ToString(CultureInfo.InvariantCulture);
                    TxtHeroInt.Text = (useDefault ? _archetype.BaseInt : u.HeroIntelligence).ToString(CultureInfo.InvariantCulture);
                    UpdateHeroAttrsEnabledState(useDefault);
                }
                else
                {
                    ChkUseDefaultAttrs.Visibility = Visibility.Collapsed;
                    PnlHeroLevelRow.Visibility = Visibility.Collapsed;
                    PnlHeroAttrsCol.Visibility = Visibility.Collapsed;
                }
            }
        }
        else if (_entity is W3PlacedDoodad d)
        {
            Title = d.IsDestructible ? "Propiedades de Destructible" : "Propiedades de Decorado";
            TxtEntityTitle.Text = $"{(string.IsNullOrWhiteSpace(d.Name) ? d.Rawcode : d.Name)} ({d.CreationNumber})";
            TxtEntitySubtitle.Text = $"{(d.IsDestructible ? "Destructible" : "Doodad")}  |  ID: {d.Rawcode}";
            TxtEntityLevel.Visibility = Visibility.Collapsed;

            var baseMeta = _baseData?.GetBaseObject(d.Rawcode);
            if (_blpService != null && baseMeta != null && !string.IsNullOrWhiteSpace(baseMeta.IconPath))
            {
                ImgEntityIcon.Source = _blpService.GetIcon(baseMeta.IconPath, _project);
            }

            TabGeneral.Visibility = Visibility.Visible;
            TabAbilities.Visibility = Visibility.Collapsed;
            TabInventory.Visibility = Visibility.Collapsed;
            TabItemDrops.Visibility = Visibility.Collapsed;
            TabDescription.Visibility = Visibility.Collapsed;
            MainTabs.SelectedItem = TabGeneral;

            PnlUnitOwner.Visibility = Visibility.Collapsed;
            PnlFacingRow.Visibility = Visibility.Visible;
            ChkUseDefaultAttrs.Visibility = Visibility.Collapsed;
            PnlGoldRow.Visibility = Visibility.Collapsed;
            PnlWaygateRow.Visibility = Visibility.Collapsed;
            GrdUnitStats.Visibility = Visibility.Collapsed;
            PnlTargetAcqRow.Visibility = Visibility.Collapsed;
            PnlDoodadStats.Visibility = Visibility.Visible;
            PnlDoodadLifeRow.Visibility = d.IsDestructible ? Visibility.Visible : Visibility.Collapsed;
            ExpRandomUnit.Visibility = Visibility.Collapsed;

            TxtAngle.Text = d.AngleDegrees.ToString("0.##", CultureInfo.InvariantCulture);
            TxtDoodadLife.Text = d.Life.ToString(CultureInfo.InvariantCulture);
            TxtDoodadVariation.Text = d.Variation.ToString(CultureInfo.InvariantCulture);
            string stateTag = d.Flags switch
            {
                0 => "0",
                1 => "1",
                4 or 6 => "6",
                _ => "2"
            };
            SelectComboByTag(CmbDoodadState, stateTag);
            TxtPosX.Text = d.X.ToString("0.##", CultureInfo.InvariantCulture);
            TxtPosY.Text = d.Y.ToString("0.##", CultureInfo.InvariantCulture);
            TxtPosZ.Text = d.Z.ToString("0.##", CultureInfo.InvariantCulture);
            float syD = d.ScaleY > 0 ? d.ScaleY : d.Scale;
            float szD = d.ScaleZ > 0 ? d.ScaleZ : d.Scale;
            bool uniD = MathF.Abs(d.Scale - syD) < 0.001f && MathF.Abs(d.Scale - szD) < 0.001f;
            ChkUniformScale.IsChecked = uniD;
            TxtScale.Text = d.Scale.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleY.Text = syD.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleZ.Text = szD.ToString("0.##", CultureInfo.InvariantCulture);
            TxtScaleY.IsEnabled = !uniD;
            TxtScaleZ.IsEnabled = !uniD;
            ExpAdvancedPos.IsExpanded = true;
        }
    }

    private void PopulateWaygateCombo(W3PlacedUnit u)
    {
        var waygateOpts = new List<WaygateRegionOption>
        {
            new() { RegionId = -1, Label = "(Ninguna)" }
        };
        foreach (var reg in _project.Regions.OrderBy(r => r.CreationNumber))
        {
            waygateOpts.Add(new WaygateRegionOption
            {
                RegionId = reg.CreationNumber,
                Label = $"{reg.Name} (#{reg.CreationNumber})"
            });
        }
        CmbWaygateRegion.ItemsSource = waygateOpts;
        CmbWaygateRegion.SelectedItem = waygateOpts.FirstOrDefault(r => r.RegionId == u.WaygateDestinationRegionId) ?? waygateOpts[0];
    }

    private void PopulateAbilitiesTab()
    {
        var items = new List<AbilityDisplayItem>();
        if (_archetype != null)
        {
            foreach (var code in _archetype.AbilityRawcodes)
            {
                var customAbil = _project.Objects.FirstOrDefault(
                    o => string.Equals(o.Rawcode, code, StringComparison.OrdinalIgnoreCase));
                var baseAbil = _baseData?.GetBaseObject(code);
                var name = customAbil?.Name;
                if (string.IsNullOrWhiteSpace(name))
                    name = baseAbil?.Name;
                if (string.IsNullOrWhiteSpace(name))
                    name = code;

                var iconPath = customAbil?.IconPath;
                if (string.IsNullOrWhiteSpace(iconPath))
                    iconPath = baseAbil?.IconPath;

                items.Add(new AbilityDisplayItem
                {
                    Icon = _blpService != null && !string.IsNullOrWhiteSpace(iconPath)
                        ? _blpService.GetIcon(iconPath, _project)
                        : null,
                    Name = name!,
                    Subtitle = $"Rawcode: {code}"
                });
            }
        }

        LstAbilities.ItemsSource = items;
        TxtNoAbilities.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateDropSets(W3PlacedUnit u)
    {
        _workingSets.Clear();
        foreach (var set in u.ItemDropSets)
        {
            _workingSets.Add(set.Select(i => new W3UnitItemDrop { ItemRawcode = i.ItemRawcode, Chance = i.Chance }).ToList());
        }
        RefreshItemSetsList();
    }

    private TextBox[] GetInventorySlotBoxes() => new[]
    {
        TxtInvSlot0, TxtInvSlot1, TxtInvSlot2, TxtInvSlot3, TxtInvSlot4, TxtInvSlot5
    };

    private TextBlock[] GetInventorySlotLabels() => new[]
    {
        TxtInvName0, TxtInvName1, TxtInvName2, TxtInvName3, TxtInvName4, TxtInvName5
    };

    private void PopulateInventoryTab(W3PlacedUnit u)
    {
        var boxes = GetInventorySlotBoxes();
        for (int s = 0; s < 6; s++)
        {
            var entry = u.InventoryItems.FirstOrDefault(i => i.Slot == s);
            boxes[s].Text = entry?.ItemRawcode ?? string.Empty;
            UpdateInventorySlotName(s, boxes[s].Text);
        }
    }

    private void UpdateInventorySlotName(int slot, string rawcode)
    {
        var labels = GetInventorySlotLabels();
        if (slot < 0 || slot >= labels.Length) return;

        var code = (rawcode ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(code))
        {
            labels[slot].Text = "(Vacía)";
            return;
        }
        if (code.Length != 4)
        {
            labels[slot].Text = "(Rawcode incompleto — 4 caracteres)";
            return;
        }
        var custom = _project.Objects.FirstOrDefault(o => string.Equals(o.Rawcode, code, StringComparison.OrdinalIgnoreCase));
        var baseObj = _baseData?.GetBaseObject(code);
        var name = !string.IsNullOrWhiteSpace(custom?.Name) ? custom.Name : baseObj?.Name;
        labels[slot].Text = string.IsNullOrWhiteSpace(name) ? $"[{code}] (Ítem personalizado)" : $"[{code}] {name}";
    }

    private void TxtInvSlot_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb && int.TryParse(tb.Tag?.ToString(), out int slot))
            UpdateInventorySlotName(slot, tb.Text);
    }

    private void BtnClearInvSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int slot))
        {
            var boxes = GetInventorySlotBoxes();
            if (slot >= 0 && slot < boxes.Length)
                boxes[slot].Text = string.Empty;
        }
    }

    private void BtnClearAllInvSlots_Click(object sender, RoutedEventArgs e)
    {
        foreach (var tb in GetInventorySlotBoxes())
            tb.Text = string.Empty;
    }

    private void PopulateRandomUnit(W3PlacedUnit u)
    {
        SelectComboByTag(CmbRandomUnitMode, u.RandomDataMode.ToString(CultureInfo.InvariantCulture));
        TxtRandomAnyLevel.Text = u.RandomAnyLevel.ToString(CultureInfo.InvariantCulture);
        TxtRandomAnyClass.Text = u.RandomAnyItemClass.ToString(CultureInfo.InvariantCulture);
        TxtRandomGlobalTableId.Text = u.RandomGlobalTableId.ToString(CultureInfo.InvariantCulture);
        TxtRandomGlobalCol.Text = u.RandomGlobalTableColumn.ToString(CultureInfo.InvariantCulture);
        TxtRandomCustomEntries.Text = string.Join(", ", u.RandomCustomUnits.Select(r => $"{r.UnitRawcode}:{r.Chance}"));
        UpdateRandomUnitPanelsVisibility(u.RandomDataMode);
        if (u.RandomDataMode >= 0)
            ExpRandomUnit.IsExpanded = true;
    }

    private void CmbRandomUnitMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbRandomUnitMode?.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out int mode))
        {
            UpdateRandomUnitPanelsVisibility(mode);
        }
    }

    private void UpdateRandomUnitPanelsVisibility(int mode)
    {
        if (PnlRandomAny == null || PnlRandomGlobal == null || PnlRandomCustom == null) return;
        PnlRandomAny.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        PnlRandomGlobal.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        PnlRandomCustom.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private void UpdateHeroAttrsEnabledState(bool useDefault)
    {
        var editable = !useDefault;
        TxtHeroStr.IsEnabled = editable;
        TxtHeroAgi.IsEnabled = editable;
        TxtHeroInt.IsEnabled = editable;

        if (!_isInitializing && useDefault && _archetype != null)
        {
            TxtHeroStr.Text = _archetype.BaseStr.ToString(CultureInfo.InvariantCulture);
            TxtHeroAgi.Text = _archetype.BaseAgi.ToString(CultureInfo.InvariantCulture);
            TxtHeroInt.Text = _archetype.BaseInt.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void ChkUseDefaultAttrs_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        UpdateHeroAttrsEnabledState(ChkUseDefaultAttrs.IsChecked == true);
    }

    private void RadAcq_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (TxtTargetAcqCustom != null)
        {
            TxtTargetAcqCustom.IsEnabled = RadAcqCustom.IsChecked == true;
        }
    }

    private void RefreshItemSetsList()
    {
        var prevIdx = LstItemSets.SelectedIndex;
        var vms = _workingSets.Select((s, i) => new DropSetViewModel { Index = i, Items = s }).ToList();
        LstItemSets.ItemsSource = vms;
        if (vms.Count > 0)
        {
            LstItemSets.SelectedIndex = prevIdx >= 0 && prevIdx < vms.Count ? prevIdx : 0;
        }
        else
        {
            PnlSelectedSet.IsEnabled = false;
            LstSetItems.ItemsSource = null;
        }
    }

    private void RefreshSetItemsList()
    {
        if (LstItemSets.SelectedItem is DropSetViewModel vm)
        {
            PnlSelectedSet.IsEnabled = true;
            TxtSetTitle.Text = $"Contenido de Set {vm.Index + 1} (Probabilidad total: {vm.Items.Sum(i => i.Chance)}%)";
            LstSetItems.ItemsSource = vm.Items.Select(drop =>
            {
                var itemMeta = _baseData?.GetBaseObject(drop.ItemRawcode);
                var name = itemMeta?.Name ?? drop.ItemRawcode;
                return new DropEntryViewModel
                {
                    Drop = drop,
                    Display = $"[{drop.ItemRawcode}] {name} — {drop.Chance}%"
                };
            }).ToList();
        }
        else
        {
            PnlSelectedSet.IsEnabled = false;
            LstSetItems.ItemsSource = null;
        }
    }

    private void LstItemSets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshSetItemsList();
    }

    private void BtnAddItemSet_Click(object sender, RoutedEventArgs e)
    {
        _workingSets.Add(new List<W3UnitItemDrop>());
        RefreshItemSetsList();
        LstItemSets.SelectedIndex = _workingSets.Count - 1;
    }

    private void BtnRemoveItemSet_Click(object sender, RoutedEventArgs e)
    {
        if (LstItemSets.SelectedItem is DropSetViewModel vm && vm.Index >= 0 && vm.Index < _workingSets.Count)
        {
            _workingSets.RemoveAt(vm.Index);
            RefreshItemSetsList();
        }
    }

    private void BtnClearAllSets_Click(object sender, RoutedEventArgs e)
    {
        _workingSets.Clear();
        RefreshItemSetsList();
    }

    private void BtnAddItemToSet_Click(object sender, RoutedEventArgs e)
    {
        if (LstItemSets.SelectedItem is not DropSetViewModel vm) return;
        var rawcode = TxtItemId.Text.Trim();
        if (rawcode.Length != 4)
        {
            MessageBox.Show("El Rawcode del ítem debe tener exactamente 4 caracteres (ej. 'rat6', 'phea').", "Rawcode inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TxtItemChance.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chance))
        {
            chance = 100;
        }
        chance = Math.Clamp(chance, 0, 100);
        vm.Items.Add(new W3UnitItemDrop { ItemRawcode = rawcode, Chance = chance });
        RefreshItemSetsList();
        RefreshSetItemsList();
    }

    private void BtnRemoveItemFromSet_Click(object sender, RoutedEventArgs e)
    {
        if (LstItemSets.SelectedItem is not DropSetViewModel vm || LstSetItems.SelectedItem is not DropEntryViewModel entry) return;
        vm.Items.Remove(entry.Drop);
        RefreshItemSetsList();
        RefreshSetItemsList();
    }

    private void ChkUniformScale_Changed(object sender, RoutedEventArgs e)
    {
        if (TxtScaleY == null || TxtScaleZ == null) return;
        bool uniform = ChkUniformScale.IsChecked == true;
        TxtScaleY.IsEnabled = !uniform;
        TxtScaleZ.IsEnabled = !uniform;
        if (uniform && TxtScale != null)
        {
            TxtScaleY.Text = TxtScale.Text;
            TxtScaleZ.Text = TxtScale.Text;
        }
    }

    private void TxtScale_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing || ChkUniformScale?.IsChecked != true) return;
        if (TxtScaleY != null) TxtScaleY.Text = TxtScale.Text;
        if (TxtScaleZ != null) TxtScaleZ.Text = TxtScale.Text;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        var inv = CultureInfo.InvariantCulture;

        if (_entity is W3PlacedUnit u)
        {
            if (_archetype?.IsItem == true)
            {
                ChangesApplied = false;
                DialogResult = true;
                return;
            }

            if (CmbOwner.SelectedItem is PlayerOwnerOption owner)
            {
                u.PlayerId = owner.PlayerId;
            }

            if (float.TryParse(TxtPosX.Text.Replace(',', '.'), NumberStyles.Float, inv, out var px)) u.X = px;
            if (float.TryParse(TxtPosY.Text.Replace(',', '.'), NumberStyles.Float, inv, out var py)) u.Y = py;
            if (float.TryParse(TxtPosZ.Text.Replace(',', '.'), NumberStyles.Float, inv, out var pz)) u.Z = pz;
            if (float.TryParse(TxtScale.Text.Replace(',', '.'), NumberStyles.Float, inv, out var sc) && sc > 0)
            {
                float sy = ChkUniformScale.IsChecked == true || !float.TryParse(TxtScaleY.Text.Replace(',', '.'), NumberStyles.Float, inv, out var parsedSy) ? sc : parsedSy;
                float sz = ChkUniformScale.IsChecked == true || !float.TryParse(TxtScaleZ.Text.Replace(',', '.'), NumberStyles.Float, inv, out var parsedSz) ? sc : parsedSz;
                var clamped = PlacementTransformHelper.ClampNonUniformScale(sc, sy, sz);
                u.Scale = clamped.ScaleX;
                u.ScaleY = clamped.ScaleY;
                u.ScaleZ = clamped.ScaleZ;
            }

            if (_archetype?.IsGoldMine == true)
            {
                if (int.TryParse(TxtGoldAmount.Text.Trim(), NumberStyles.Integer, inv, out var gold))
                    u.GoldAmount = Math.Max(0, gold);
            }
            else if (!(_archetype?.IsBuilding == true && _archetype?.IsInvulnerable == true))
            {
                if (PnlUnitHpRow.Visibility == Visibility.Visible &&
                    int.TryParse(TxtUnitHp.Text.Trim(), NumberStyles.Integer, inv, out var hp))
                {
                    u.HP = (_originalUnitHp < 0 && hp == 100) ? -1 : Math.Clamp(hp, 1, 1000000);
                }

                if (PnlUnitMpRow.Visibility == Visibility.Visible &&
                    int.TryParse(TxtUnitMp.Text.Trim(), NumberStyles.Integer, inv, out var mp))
                {
                    u.MP = (_originalUnitMp < 0 && _archetype != null && mp == _archetype.BaseMp) ? -1 : Math.Max(0, mp);
                }

                if (_archetype?.IsBuilding != true)
                {
                    if (double.TryParse(TxtAngle.Text.Replace(',', '.'), NumberStyles.Float, inv, out var ang))
                        u.AngleDegrees = ang;

                    if (RadAcqCamp.IsChecked == true)
                        u.TargetAcquisition = -2f;
                    else if (RadAcqCustom.IsChecked == true &&
                             float.TryParse(TxtTargetAcqCustom.Text.Replace(',', '.'), NumberStyles.Float, inv, out var acq))
                        u.TargetAcquisition = acq;
                    else
                        u.TargetAcquisition = -1f;

                    if (_archetype?.IsHero == true)
                    {
                        if (int.TryParse(TxtHeroLevel.Text.Trim(), NumberStyles.Integer, inv, out var lvl))
                            u.Level = Math.Clamp(lvl, 1, 10000);

                        if (ChkUseDefaultAttrs.IsChecked == true)
                        {
                            u.HeroStrength = 0;
                            u.HeroAgility = 0;
                            u.HeroIntelligence = 0;
                        }
                        else
                        {
                            if (int.TryParse(TxtHeroStr.Text.Trim(), NumberStyles.Integer, inv, out var hstr)) u.HeroStrength = Math.Max(0, hstr);
                            if (int.TryParse(TxtHeroAgi.Text.Trim(), NumberStyles.Integer, inv, out var hagi)) u.HeroAgility = Math.Max(0, hagi);
                            if (int.TryParse(TxtHeroInt.Text.Trim(), NumberStyles.Integer, inv, out var hint)) u.HeroIntelligence = Math.Max(0, hint);
                        }
                    }
                }
            }

            if (_archetype?.IsWaygate == true && CmbWaygateRegion.SelectedItem is WaygateRegionOption wOpt)
            {
                u.WaygateDestinationRegionId = wOpt.RegionId;
            }

            u.ItemDropSets.Clear();
            foreach (var s in _workingSets)
            {
                if (s.Count > 0)
                    u.ItemDropSets.Add(s);
            }

            // Apply 6-slot Hero/Unit Inventory
            u.InventoryItems.Clear();
            var invBoxes = GetInventorySlotBoxes();
            for (int slot = 0; slot < invBoxes.Length; slot++)
            {
                var rawCode = invBoxes[slot].Text.Trim();
                if (rawCode.Length == 4)
                {
                    u.InventoryItems.Add(new W3InventorySlotItem
                    {
                        Slot = slot,
                        ItemRawcode = rawCode
                    });
                }
            }

            // Apply Random Unit/Building Data
            if (CmbRandomUnitMode.SelectedItem is ComboBoxItem randItem &&
                int.TryParse(randItem.Tag?.ToString(), out int randMode))
            {
                u.RandomDataMode = randMode;
                if (randMode == 0)
                {
                    if (int.TryParse(TxtRandomAnyLevel.Text.Trim(), NumberStyles.Integer, inv, out int lvlAny))
                        u.RandomAnyLevel = lvlAny;
                    if (byte.TryParse(TxtRandomAnyClass.Text.Trim(), NumberStyles.Integer, inv, out byte clsAny))
                        u.RandomAnyItemClass = clsAny;
                }
                else if (randMode == 1)
                {
                    if (int.TryParse(TxtRandomGlobalTableId.Text.Trim(), NumberStyles.Integer, inv, out int tid))
                        u.RandomGlobalTableId = Math.Max(0, tid);
                    if (int.TryParse(TxtRandomGlobalCol.Text.Trim(), NumberStyles.Integer, inv, out int col))
                        u.RandomGlobalTableColumn = Math.Max(0, col);
                }
                else if (randMode == 2)
                {
                    u.RandomCustomUnits.Clear();
                    var tokens = TxtRandomCustomEntries.Text.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var tok in tokens)
                    {
                        var parts = tok.Split(':', StringSplitOptions.TrimEntries);
                        if (parts.Length >= 1 && parts[0].Length == 4)
                        {
                            int chance = parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, inv, out int ch)
                                ? Math.Clamp(ch, 0, 100)
                                : 100;
                            u.RandomCustomUnits.Add(new W3RandomUnitEntry { UnitRawcode = parts[0], Chance = chance });
                        }
                    }
                }
            }

            ChangesApplied = true;
        }
        else if (_entity is W3PlacedDoodad d)
        {
            if (double.TryParse(TxtAngle.Text.Replace(',', '.'), NumberStyles.Float, inv, out var ang)) d.AngleDegrees = ang;
            if (float.TryParse(TxtPosX.Text.Replace(',', '.'), NumberStyles.Float, inv, out var px)) d.X = px;
            if (float.TryParse(TxtPosY.Text.Replace(',', '.'), NumberStyles.Float, inv, out var py)) d.Y = py;
            if (float.TryParse(TxtPosZ.Text.Replace(',', '.'), NumberStyles.Float, inv, out var pz)) d.Z = pz;
            if (float.TryParse(TxtScale.Text.Replace(',', '.'), NumberStyles.Float, inv, out var sc) && sc > 0)
            {
                float sy = ChkUniformScale.IsChecked == true || !float.TryParse(TxtScaleY.Text.Replace(',', '.'), NumberStyles.Float, inv, out var parsedSy) ? sc : parsedSy;
                float sz = ChkUniformScale.IsChecked == true || !float.TryParse(TxtScaleZ.Text.Replace(',', '.'), NumberStyles.Float, inv, out var parsedSz) ? sc : parsedSz;
                var clamped = PlacementTransformHelper.ClampNonUniformScale(sc, sy, sz);
                d.Scale = clamped.ScaleX;
                d.ScaleY = clamped.ScaleY;
                d.ScaleZ = clamped.ScaleZ;
            }
            if (int.TryParse(TxtDoodadVariation.Text.Trim(), NumberStyles.Integer, inv, out var varIdx)) d.Variation = Math.Max(0, varIdx);
            if (d.IsDestructible && byte.TryParse(TxtDoodadLife.Text.Trim(), NumberStyles.Integer, inv, out var life)) d.Life = Math.Clamp(life, (byte)0, (byte)100);
            if (CmbDoodadState.SelectedItem is ComboBoxItem stateItem &&
                byte.TryParse(stateItem.Tag?.ToString(), out byte stateByte))
            {
                d.Flags = stateByte;
            }
            ChangesApplied = true;
        }

        DialogResult = true;
    }
}
