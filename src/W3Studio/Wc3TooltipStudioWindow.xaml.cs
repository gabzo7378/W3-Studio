using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using W3Studio.Controls;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class Wc3TooltipStudioWindow : Window
{
    private readonly W3ObjectEntry? _activeEntry;
    private readonly MapProject? _project;
    private readonly WarcraftBaseDataService? _baseData;
    private TextBox _lastFocusedBox;
    private bool _suppressPresetEvent;

    public bool AnyChangesApplied { get; private set; }

    public Wc3TooltipStudioWindow(
        W3ObjectEntry? activeEntry,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        int initialTabIndex = 0)
    {
        InitializeComponent();
        _activeEntry = activeEntry;
        _project = project;
        _baseData = baseData;
        _lastFocusedBox = TxtStudioExtended;

        BuildOfficialColorPaletteButtons();
        BuildInteractiveQwerGrid();
        LoadActiveEntryIntoStudio();
        UpdateGradientSwatchPreviews();
        RunConflictScan();

        if (initialTabIndex >= 0 && initialTabIndex < TabsStudio.Items.Count)
            TabsStudio.SelectedIndex = initialTabIndex;
    }

    private void LoadActiveEntryIntoStudio()
    {
        if (_activeEntry == null)
        {
            TxtStudioHeaderTitle.Text = "Estudio Independiente de Tooltips y Hotkeys";
            TxtStudioHeaderSub.Text = "No hay objeto seleccionado — puedes diseñar texto enriquecido y copiarlo al portapapeles.";
            BtnApplyTooltipsToObject.IsEnabled = false;
            BtnApplyQwerSingle.IsEnabled = false;
            TxtStudioBasic.Text = "[|cffffcc00Q|r] Golpe de Tormenta";
            TxtStudioExtended.Text = Wc3ColorizerAndHotkeyService.BuildTooltipTemplate(W3ObjectCategory.Abilities, "AHtb", "Golpe de Tormenta");
            RefreshLivePreviewAndBytes();
            return;
        }

        string cleanName = Wc3ColorizerAndHotkeyService.StripColorTags(_activeEntry.Name);
        TxtStudioHeaderTitle.Text = $"{cleanName} [{_activeEntry.Rawcode}]";
        TxtStudioHeaderSub.Text = $"Categoría: {_activeEntry.Category} • Posición Carta: ({_activeEntry.ButtonPosX}, {_activeEntry.ButtonPosY}) • Hotkey actual: [{(string.IsNullOrEmpty(_activeEntry.Hotkey) ? "-" : _activeEntry.Hotkey)}]";
        ImgStudioHeaderIcon.Source = _activeEntry.IconBitmap;
        ImgStudioPreviewIcon.Source = _activeEntry.IconBitmap;

        TxtStudioBasic.Text = _activeEntry.TooltipBasic ?? string.Empty;
        TxtStudioExtended.Text = _activeEntry.TooltipExtended ?? string.Empty;

        RefreshLivePreviewAndBytes();
        UpdateQwerGridHighlight();
    }

    private void BuildOfficialColorPaletteButtons()
    {
        WrapColorSwatches.Children.Clear();
        foreach (var (name, hex, color) in Wc3ColorizerAndHotkeyService.OfficialWc3Palette)
        {
            var capturedColor = color;
            var btn = new Button
            {
                Margin = new Thickness(0, 0, 5, 4),
                Padding = new Thickness(6, 2, 6, 2),
                Style = (Style)FindResource("Win10ClassicButton"),
                ToolTip = $"{name} (|cff{hex}...|r)",
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Border
                        {
                            Width = 12,
                            Height = 12,
                            Background = new SolidColorBrush(capturedColor),
                            BorderBrush = Brushes.DimGray,
                            BorderThickness = new Thickness(1),
                            Margin = new Thickness(0, 0, 5, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = name.Split(' ')[0],
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            btn.Click += (_, _) => ApplySolidColorToTarget(capturedColor);
            WrapColorSwatches.Children.Add(btn);
        }
    }

    private void StudioTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
            _lastFocusedBox = tb;
    }

    private void StudioTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshLivePreviewAndBytes();
    }

    private void ChkSimulateFormulas_Changed(object sender, RoutedEventArgs e)
    {
        RefreshLivePreviewAndBytes();
    }

    private void RefreshLivePreviewAndBytes()
    {
        if (TxtLivePreviewBasic == null || TxtLivePreviewExtended == null || TxtByteCounter == null)
            return;

        string basic = TxtStudioBasic?.Text ?? string.Empty;
        string ext = TxtStudioExtended?.Text ?? string.Empty;

        bool simFormulas = ChkSimulateFormulas?.IsChecked != false;
        string previewBasic = basic;
        string previewExt = ext;
        int resolvedTotal = 0;
        var unresolvedAll = new System.Collections.Generic.List<string>();

        if (simFormulas)
        {
            var rBasic = Wc3TooltipAndCustomKeysService.EvaluateTooltipFormulas(basic, _project, _baseData, _activeEntry);
            var rExt = Wc3TooltipAndCustomKeysService.EvaluateTooltipFormulas(ext, _project, _baseData, _activeEntry);
            previewBasic = rBasic.ResolvedText;
            previewExt = rExt.ResolvedText;
            resolvedTotal = rBasic.ResolvedCount + rExt.ResolvedCount;
            unresolvedAll.AddRange(rBasic.UnresolvedTokens);
            unresolvedAll.AddRange(rExt.UnresolvedTokens);
        }

        Wc3TooltipRenderer.RenderToTextBlock(TxtLivePreviewBasic, previewBasic);
        Wc3TooltipRenderer.RenderToTextBlock(TxtLivePreviewExtended, previewExt);

        if (PanelPreviewCosts != null)
        {
            PanelPreviewCosts.Children.Clear();
            var costs = Wc3TooltipAndCustomKeysService.ExtractTooltipCostSummary(_activeEntry, _baseData, 1);
            void AddBadge(string label, Color fg)
            {
                PanelPreviewCosts.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(fg),
                    Margin = new Thickness(0, 0, 10, 0)
                });
            }
            if (costs.GoldCost > 0) AddBadge($"🪙 {costs.GoldCost}", Color.FromRgb(0xFE, 0xD3, 0x12));
            if (costs.LumberCost > 0) AddBadge($"🪵 {costs.LumberCost}", Color.FromRgb(0x74, 0xD6, 0x80));
            if (costs.FoodUsed > 0) AddBadge($"🍖 {costs.FoodUsed}", Color.FromRgb(0xF5, 0xC6, 0x6D));
            if (costs.ManaCost > 0) AddBadge($"💧 {costs.ManaCost} Maná", Color.FromRgb(0x4D, 0xB8, 0xFF));
            if (costs.CooldownSeconds > 0) AddBadge($"⏱ {costs.CooldownSeconds:0.#}s", Color.FromRgb(0xC8, 0xD4, 0xE3));
        }

        if (TxtFormulaStatus != null)
        {
            if (!simFormulas)
                TxtFormulaStatus.Text = "Modo crudo: mostrando etiquetas <Raw,Campo> sin evaluar.";
            else if (resolvedTotal == 0 && unresolvedAll.Count == 0)
                TxtFormulaStatus.Text = string.Empty;
            else if (unresolvedAll.Count == 0)
                TxtFormulaStatus.Text = $"✔ {resolvedTotal} fórmula(s) dinámica(s) resuelta(s) con valores reales del mapa.";
            else
                TxtFormulaStatus.Text = $"✔ {resolvedTotal} resuelta(s) • ⚠ {unresolvedAll.Count} sin resolver: {string.Join(", ", unresolvedAll.Distinct().Take(4))}";
        }

        int byteCount = Encoding.UTF8.GetByteCount(ext);
        TxtByteCounter.Text = $"Ubertooltip: {byteCount} / 4095 bytes UTF-8";
        TxtByteCounter.Foreground = byteCount > 4095
            ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            : (Brush)FindResource("ThemeTextMuted");
    }

    private void ApplySolidColorToTarget(Color color)
    {
        var box = _lastFocusedBox ?? TxtStudioExtended;
        if (box.SelectionLength > 0)
        {
            string wrapped = Wc3ColorizerAndHotkeyService.WrapWithColor(
                Wc3ColorizerAndHotkeyService.StripColorTags(box.SelectedText),
                color);
            ReplaceBoxSelection(box, wrapped);
        }
        else if (!string.IsNullOrEmpty(box.Text))
        {
            box.Text = Wc3ColorizerAndHotkeyService.WrapWithColor(
                Wc3ColorizerAndHotkeyService.StripColorTags(box.Text),
                color);
        }
        box.Focus();
    }

    private void CmbGradientPresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetEvent || TxtGradStart == null || TxtGradMiddle == null || TxtGradEnd == null || ChkGradMiddle == null)
            return;

        if (CmbGradientPresets.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            var parts = tag.Split('|');
            if (parts.Length == 3)
            {
                _suppressPresetEvent = true;
                TxtGradStart.Text = parts[0];
                if (!string.IsNullOrEmpty(parts[1]))
                {
                    ChkGradMiddle.IsChecked = true;
                    TxtGradMiddle.Text = parts[1];
                }
                else
                {
                    ChkGradMiddle.IsChecked = false;
                }
                TxtGradEnd.Text = parts[2];
                _suppressPresetEvent = false;
                UpdateGradientSwatchPreviews();
            }
        }
    }

    private void TxtGradHex_TextChanged(object sender, RoutedEventArgs e)
    {
        UpdateGradientSwatchPreviews();
    }

    private void UpdateGradientSwatchPreviews()
    {
        if (BorderGradStartPreview == null || BorderGradMiddlePreview == null || BorderGradEndPreview == null)
            return;

        BorderGradStartPreview.Background = new SolidColorBrush(ParseHexColor(TxtGradStart.Text, Color.FromRgb(0xFF, 0xCC, 0x00)));
        BorderGradMiddlePreview.Background = new SolidColorBrush(ParseHexColor(TxtGradMiddle.Text, Color.FromRgb(0xFF, 0x88, 0x00)));
        BorderGradMiddlePreview.Opacity = ChkGradMiddle.IsChecked == true ? 1.0 : 0.35;
        BorderGradEndPreview.Background = new SolidColorBrush(ParseHexColor(TxtGradEnd.Text, Color.FromRgb(0xFF, 0x66, 0x00)));
    }

    private void BtnApplyGradient_Click(object sender, RoutedEventArgs e)
    {
        var box = _lastFocusedBox ?? TxtStudioBasic;
        Color start = ParseHexColor(TxtGradStart.Text, Color.FromRgb(0xFF, 0xCC, 0x00));
        Color end = ParseHexColor(TxtGradEnd.Text, Color.FromRgb(0xFF, 0x66, 0x00));
        Color? middle = ChkGradMiddle.IsChecked == true
            ? ParseHexColor(TxtGradMiddle.Text, Color.FromRgb(0xFF, 0x88, 0x00))
            : null;

        if (box.SelectionLength > 0)
        {
            string grad = Wc3ColorizerAndHotkeyService.ApplyGradient(box.SelectedText, start, end, middle);
            ReplaceBoxSelection(box, grad);
        }
        else if (!string.IsNullOrEmpty(box.Text))
        {
            box.Text = Wc3ColorizerAndHotkeyService.ApplyGradient(box.Text, start, end, middle);
        }
        box.Focus();
    }

    private void BtnStripColors_Click(object sender, RoutedEventArgs e)
    {
        var box = _lastFocusedBox ?? TxtStudioExtended;
        if (box.SelectionLength > 0)
        {
            ReplaceBoxSelection(box, Wc3ColorizerAndHotkeyService.StripColorTags(box.SelectedText));
        }
        else
        {
            box.Text = Wc3ColorizerAndHotkeyService.StripColorTags(box.Text);
        }
        box.Focus();
    }

    private void BtnInsertNewlineTag_Click(object sender, RoutedEventArgs e)
    {
        var box = _lastFocusedBox ?? TxtStudioExtended;
        ReplaceBoxSelection(box, "|n");
        box.Focus();
    }

    private void BtnInsertDynamicDataRef_Click(object sender, RoutedEventArgs e)
    {
        string raw = _activeEntry?.Rawcode ?? "A000";
        var box = _lastFocusedBox ?? TxtStudioExtended;
        ReplaceBoxSelection(box, $"<{raw},DataA1>");
        box.Focus();
    }

    private void BtnInsertWc3Template_Click(object sender, RoutedEventArgs e)
    {
        var cat = _activeEntry?.Category ?? W3ObjectCategory.Abilities;
        string raw = _activeEntry?.Rawcode ?? "A000";
        string cleanName = Wc3ColorizerAndHotkeyService.StripColorTags(_activeEntry?.Name ?? "Habilidad");
        TxtStudioExtended.Text = Wc3ColorizerAndHotkeyService.BuildTooltipTemplate(cat, raw, cleanName);
        _lastFocusedBox = TxtStudioExtended;
        TxtStudioExtended.Focus();
    }

    private void BtnCopyBasic_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(TxtStudioBasic.Text ?? string.Empty);
        TxtStudioStatus.Text = "Tooltip Básico copiado al portapapeles.";
    }

    private void BtnCopyExtended_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(TxtStudioExtended.Text ?? string.Empty);
        TxtStudioStatus.Text = "Tooltip Extendido copiado al portapapeles.";
    }

    private void BtnApplyTooltipsToObject_Click(object sender, RoutedEventArgs e)
    {
        if (_activeEntry == null)
            return;

        string basicCode = _activeEntry.Category switch
        {
            W3ObjectCategory.Abilities => "atp1",
            W3ObjectCategory.Items => "itip",
            W3ObjectCategory.Buffs => "ftip",
            W3ObjectCategory.Upgrades => "gtp1",
            _ => "utip"
        };

        string extCode = _activeEntry.Category switch
        {
            W3ObjectCategory.Abilities => "aub1",
            W3ObjectCategory.Items => "iutp",
            W3ObjectCategory.Buffs => "fube",
            W3ObjectCategory.Upgrades => "gub1",
            _ => "utub"
        };

        int preferredLv = _activeEntry.Category is W3ObjectCategory.Abilities or W3ObjectCategory.Upgrades ? 1 : 0;
        UpsertObjectStringField(_activeEntry, basicCode, preferredLv, TxtStudioBasic.Text);
        UpsertObjectStringField(_activeEntry, extCode, preferredLv, TxtStudioExtended.Text);

        _activeEntry.TooltipBasic = TxtStudioBasic.Text;
        _activeEntry.TooltipExtended = TxtStudioExtended.Text;
        _activeEntry.IsModified = true;
        _activeEntry.IsStandardUnmodified = false;

        if (_project != null)
        {
            if (!_project.Objects.Contains(_activeEntry))
                _project.Objects.Add(_activeEntry);
            _project.HasObjectEdits = true;
        }

        AnyChangesApplied = true;
        TxtStudioStatus.Text = $"✔ Tooltips aplicados correctamente a [{_activeEntry.Rawcode}].";
    }

    // ==================== PESTAÑA 2: GRILLA QWER 4x3 Y ESCÁNER DE CONFLICTOS ====================

    private void BuildInteractiveQwerGrid()
    {
        GridQwerCard.Children.Clear();
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int cx = x;
                int cy = y;
                char key = Wc3ColorizerAndHotkeyService.StandardQwerGrid[cy, cx];
                var btn = new Button
                {
                    Margin = new Thickness(2),
                    Background = new SolidColorBrush(Color.FromRgb(26, 30, 38)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(85, 90, 100)),
                    BorderThickness = new Thickness(1.5),
                    Tag = (cx, cy),
                    ToolTip = $"Mover a ({cx}, {cy}) y asignar tecla [{key}]"
                };
                btn.Click += (_, _) => AssignQwerSlotAndApply(cx, cy);
                GridQwerCard.Children.Add(btn);
            }
        }
        UpdateQwerGridHighlight();
    }

    private void UpdateQwerGridHighlight()
    {
        int bx = Math.Clamp(_activeEntry?.ButtonPosX ?? 0, 0, 3);
        int by = Math.Clamp(_activeEntry?.ButtonPosY ?? 0, 0, 2);
        char mappedKey = Wc3ColorizerAndHotkeyService.StandardQwerGrid[by, bx];
        TxtQwerActiveSlotInfo.Text = $"Casilla actual: ({bx}, {by}) → Tecla QWER [{mappedKey}]";

        foreach (var child in GridQwerCard.Children)
        {
            if (child is not Button btn || btn.Tag is not ValueTuple<int, int> pos)
                continue;

            char cellKey = Wc3ColorizerAndHotkeyService.StandardQwerGrid[pos.Item2, pos.Item1];
            bool isSelected = _activeEntry != null && pos.Item1 == bx && pos.Item2 == by;

            btn.BorderBrush = isSelected
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x00))
                : new SolidColorBrush(Color.FromRgb(80, 85, 95));
            btn.BorderThickness = isSelected ? new Thickness(2.5) : new Thickness(1);

            var panel = new Grid();
            if (isSelected && _activeEntry?.IconBitmap != null)
            {
                panel.Children.Add(new Image
                {
                    Source = _activeEntry.IconBitmap,
                    Stretch = Stretch.Fill,
                    Opacity = 0.85
                });
            }

            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 10, 12, 18)),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1, 4, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(2),
                Child = new TextBlock
                {
                    Text = cellKey.ToString(),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x00)),
                    FontWeight = FontWeights.Bold,
                    FontSize = 12
                }
            });

            panel.Children.Add(new TextBlock
            {
                Text = $"{pos.Item1},{pos.Item2}",
                Foreground = new SolidColorBrush(Color.FromRgb(150, 155, 165)),
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(4, 2, 0, 0)
            });

            btn.Content = panel;
        }
    }

    private HotkeyTooltipStyle GetSelectedHotkeyStyle()
    {
        return CmbHotkeyStyle.SelectedIndex switch
        {
            1 => HotkeyTooltipStyle.ParenSuffix,
            2 => HotkeyTooltipStyle.InlineHighlight,
            _ => HotkeyTooltipStyle.BracketPrefix
        };
    }

    private void AssignQwerSlotAndApply(int x, int y)
    {
        if (_activeEntry == null)
            return;

        _activeEntry.ButtonPosX = x;
        _activeEntry.ButtonPosY = y;
        var (xField, yField) = ObjectEditorHelper.GetButtonPositionFieldIds(_activeEntry.Category);
        UpsertObjectIntField(_activeEntry, xField, x);
        UpsertObjectIntField(_activeEntry, yField, y);

        ApplyQwerToActiveEntry();
    }

    private void BtnApplyQwerSingle_Click(object sender, RoutedEventArgs e)
    {
        ApplyQwerToActiveEntry();
    }

    private void ApplyQwerToActiveEntry()
    {
        if (_activeEntry == null)
            return;

        bool formatTip = ChkFormatTooltipOnQwer.IsChecked == true;
        bool ok = Wc3ColorizerAndHotkeyService.ApplyQwerHotkeyToEntry(
            _activeEntry,
            _baseData,
            GetSelectedHotkeyStyle(),
            formatTip);

        if (!ok)
        {
            MessageBox.Show(
                this,
                "Este tipo de objeto o coordenada de botón fuera de rango (ej. pasiva oculta 0,-11) no utiliza tecla rápida activa en la grilla 4×3.",
                "Grilla QWER",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (_project != null)
        {
            if (!_project.Objects.Contains(_activeEntry))
                _project.Objects.Add(_activeEntry);
            _project.HasObjectEdits = true;
        }

        AnyChangesApplied = true;
        TxtStudioBasic.Text = _activeEntry.TooltipBasic ?? string.Empty;
        LoadActiveEntryIntoStudio();
        RunConflictScan();
        TxtStudioStatus.Text = $"✔ Asignada tecla [{_activeEntry.Hotkey}] en casilla ({_activeEntry.ButtonPosX}, {_activeEntry.ButtonPosY}) para [{_activeEntry.Rawcode}].";
    }

    private void BtnApplyQwerBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null || _project.Objects.Count == 0)
        {
            MessageBox.Show(this, "El mapa actual aún no contiene objetos personalizados o modificados.", "Auto-QWER en Lote", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            "¿Deseas asignar automáticamente las teclas rápidas QWER/ASDF/ZXCV según la casilla (ButtonPosX, ButtonPosY) a todas las Habilidades, Unidades, Ítems y Mejoras modificadas del mapa?",
            "Auto-QWER en Lote",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        bool formatTip = ChkFormatTooltipOnQwer.IsChecked == true;
        var style = GetSelectedHotkeyStyle();
        int updated = 0;

        foreach (var obj in _project.Objects)
        {
            if (Wc3ColorizerAndHotkeyService.ApplyQwerHotkeyToEntry(obj, _baseData, style, formatTip))
                updated++;
        }

        if (updated > 0)
        {
            _project.HasObjectEdits = true;
            AnyChangesApplied = true;
            LoadActiveEntryIntoStudio();
            RunConflictScan();
        }

        TxtStudioStatus.Text = $"🚀 Auto-QWER completado: {updated} objeto(s) actualizados en el mapa.";
    }

    private void BtnScanConflicts_Click(object sender, RoutedEventArgs e)
    {
        RunConflictScan();
    }

    private void BtnExportCustomKeys_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null)
        {
            MessageBox.Show(this, "Abre un mapa primero para exportar CustomKeys.txt.", "CustomKeys.txt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar CustomKeys.txt (Warcraft III)",
            Filter = "Warcraft III CustomKeys (*.txt)|*.txt|Todos los archivos (*.*)|*.*",
            FileName = "CustomKeys.txt"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        string content = Wc3TooltipAndCustomKeysService.ExportCustomKeys(_project, _baseData, includeUnmodifiedStock: false);
        System.IO.File.WriteAllText(dlg.FileName, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        TxtStudioStatus.Text = $"✔ CustomKeys.txt exportado correctamente: {System.IO.Path.GetFileName(dlg.FileName)}";
    }

    private void BtnImportCustomKeys_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null)
        {
            MessageBox.Show(this, "Abre un mapa primero para importar CustomKeys.txt.", "CustomKeys.txt", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Importar CustomKeys.txt (Warcraft III)",
            Filter = "Warcraft III CustomKeys (*.txt)|*.txt|Todos los archivos (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        string raw = System.IO.File.ReadAllText(dlg.FileName, Encoding.UTF8);
        var res = Wc3TooltipAndCustomKeysService.ImportCustomKeysIntoProject(raw, _project, _baseData);
        if (res.UpdatedEntries > 0)
        {
            AnyChangesApplied = true;
            LoadActiveEntryIntoStudio();
            RunConflictScan();
        }
        TxtStudioStatus.Text = $"CustomKeys.txt importado: {res.UpdatedEntries} objeto(s) actualizado(s) ({res.UpdatedFields} campos), {res.SkippedSections} sección(es) sin coincidencia.";
    }

    private void RunConflictScan()
    {
        var list = Wc3ColorizerAndHotkeyService.DetectUnitAbilityConflicts(_project, _baseData);
        GridConflicts.ItemsSource = list;
        TxtConflictSummary.Text = list.Count == 0
            ? "✔ 0 conflictos encontrados en las unidades y héroes modificados del mapa."
            : $"⚠ Se detectaron {list.Count} conflicto(s) de casilla o tecla rápida:";
    }

    // ==================== UTILIDADES INTERNAS ====================

    private static void ReplaceBoxSelection(TextBox box, string replacement)
    {
        int start = box.SelectionStart;
        int len = box.SelectionLength;
        string current = box.Text ?? string.Empty;
        box.Text = current.Substring(0, start) + replacement + current.Substring(start + len);
        box.SelectionStart = start + replacement.Length;
        box.SelectionLength = 0;
    }

    private static Color ParseHexColor(string? hexText, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hexText))
            return fallback;
        string clean = hexText.Trim().TrimStart('#');
        if (clean.Length == 6 &&
            byte.TryParse(clean.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(clean.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(clean.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return Color.FromRgb(r, g, b);
        }
        return fallback;
    }

    private static void UpsertObjectStringField(W3ObjectEntry entry, string fieldId, int level, string value)
    {
        var existing = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase) &&
            (level == 0 ? f.Level <= 1 : f.Level == level));
        if (existing != null)
        {
            existing.RawValue = value;
            existing.ResolvedValue = value;
            existing.IsModified = true;
        }
        else
        {
            entry.Fields.Add(new W3ObjectField
            {
                FieldId = fieldId,
                FieldIntId = WarcraftBaseDataService.RawcodeToInt(fieldId),
                FieldName = fieldId,
                Level = level,
                DataType = War3Net.Build.Object.ObjectDataType.String,
                RawValue = value,
                ResolvedValue = value,
                IsModified = true
            });
        }
    }

    private static void UpsertObjectIntField(W3ObjectEntry entry, string fieldId, int value)
    {
        string str = value.ToString(CultureInfo.InvariantCulture);
        var existing = entry.Fields.FirstOrDefault(f => f.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.RawValue = str;
            existing.ResolvedValue = str;
            existing.IsModified = true;
        }
        else
        {
            entry.Fields.Add(new W3ObjectField
            {
                FieldId = fieldId,
                FieldIntId = WarcraftBaseDataService.RawcodeToInt(fieldId),
                FieldName = fieldId,
                Level = 0,
                DataType = War3Net.Build.Object.ObjectDataType.Int,
                RawValue = str,
                ResolvedValue = str,
                IsModified = true
            });
        }
    }
}
