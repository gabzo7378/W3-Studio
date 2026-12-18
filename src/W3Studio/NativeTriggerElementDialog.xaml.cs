using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class NativeTriggerElementDialog : Window
{
    private readonly WtgEcaType _ecaType;
    private readonly TriggerDataCatalogService _catalog;
    private readonly MapProject? _project;
    private readonly List<TriggerFunctionDef> _allDefs;
    private readonly List<(string ParamType, ComboBox Input)> _paramEditors = new();
    private TriggerFunctionDef? _selectedDef;

    public GuiTriggerElement? ResultElement { get; private set; }

    public NativeTriggerElementDialog(WtgEcaType ecaType, MapProject? project = null, GuiTriggerElement? existing = null)
    {
        InitializeComponent();
        _ecaType = ecaType;
        _project = project;
        _catalog = MapMpqService.GetOrLoadTriggerDataCatalog();

        Title = ecaType switch
        {
            WtgEcaType.Event => "Catálogo Oficial 1.27b — Eventos (UI\\TriggerData.txt)",
            WtgEcaType.Condition => "Catálogo Oficial 1.27b — Condiciones (UI\\TriggerData.txt)",
            _ => "Catálogo Oficial 1.27b — Acciones (UI\\TriggerData.txt)"
        };

        var source = ecaType switch
        {
            WtgEcaType.Event => _catalog.Events.Values,
            WtgEcaType.Condition => _catalog.Conditions.Values,
            _ => _catalog.Actions.Values
        };

        _allDefs = source
            .OrderBy(d => d.CategoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        CboCategory.Items.Add("(Todas las categorías)");
        foreach (var cat in _allDefs.Select(d => d.CategoryName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x))
            CboCategory.Items.Add(cat);
        CboCategory.SelectedIndex = 0;

        ApplyFilter();

        if (existing != null && !string.IsNullOrWhiteSpace(existing.FunctionName))
        {
            var match = _allDefs.FirstOrDefault(d => d.Name.Equals(existing.FunctionName, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                LstFunctions.SelectedItem = match;
                LstFunctions.ScrollIntoView(match);
                PopulateExistingParameterValues(existing);
            }
        }
        else if (LstFunctions.Items.Count > 0)
        {
            LstFunctions.SelectedIndex = 0;
        }
    }

    private void Filter_Changed(object sender, EventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (LstFunctions == null) return;
        string? cat = CboCategory.SelectedIndex > 0 ? CboCategory.SelectedItem as string : null;
        string q = TxtSearch?.Text?.Trim() ?? string.Empty;

        var filtered = _allDefs.Where(d =>
            (cat == null || d.CategoryName.Equals(cat, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrEmpty(q) ||
             d.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             d.CategoryName.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        LstFunctions.ItemsSource = filtered;
    }

    private void LstFunctions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedDef = LstFunctions.SelectedItem as TriggerFunctionDef;
        BuildParameterEditors();
        UpdatePreview();
    }

    private void BuildParameterEditors()
    {
        PnlParameters.Children.Clear();
        _paramEditors.Clear();

        if (_selectedDef == null)
        {
            TxtSelectedTitle.Text = "Seleccione una función";
            TxtSelectedHint.Text = string.Empty;
            return;
        }

        TxtSelectedTitle.Text = $"{_selectedDef.DisplayName} ({_selectedDef.Name})";
        TxtSelectedHint.Text = string.IsNullOrWhiteSpace(_selectedDef.Hint)
            ? $"Categoría: {_selectedDef.CategoryName} — {_selectedDef.ParameterCount} parámetro(s)"
            : _selectedDef.Hint;

        if (_selectedDef.ParameterCount == 0)
        {
            PnlParameters.Children.Add(new TextBlock
            {
                Text = "Esta función oficial no requiere parámetros.",
                Foreground = (System.Windows.Media.Brush)FindResource("ThemeTextMuted"),
                FontStyle = FontStyles.Italic
            });
            return;
        }

        for (int i = 0; i < _selectedDef.ParameterCount; i++)
        {
            string pType = _selectedDef.ParameterTypes[i];
            string defVal = i < _selectedDef.Defaults.Count ? _selectedDef.Defaults[i] : string.Empty;

            PnlParameters.Children.Add(new TextBlock
            {
                Text = $"Parámetro {i + 1} ({pType}):",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, i == 0 ? 0 : 8, 0, 2)
            });

            var cbo = new ComboBox
            {
                IsEditable = true,
                Height = 26
            };

            foreach (var preset in _catalog.GetPresetsForType(pType))
                cbo.Items.Add(preset.Key);

            if (_project != null)
            {
                foreach (var gv in _project.GlobalVariables.Where(v => v.Type.Equals(pType, StringComparison.OrdinalIgnoreCase)))
                    cbo.Items.Add(gv.Name);
            }

            cbo.Text = defVal;
            cbo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdatePreview()));
            cbo.SelectionChanged += (_, _) => UpdatePreview();

            PnlParameters.Children.Add(cbo);
            _paramEditors.Add((pType, cbo));
        }
    }

    private void PopulateExistingParameterValues(GuiTriggerElement existing)
    {
        for (int i = 0; i < _paramEditors.Count; i++)
        {
            if (existing.NativeEca != null && i < existing.NativeEca.Parameters.Count)
                _paramEditors[i].Input.Text = existing.NativeEca.Parameters[i].Value;
            else if (existing.Parameters.TryGetValue($"Arg{i}", out var v))
                _paramEditors[i].Input.Text = v;
        }
        UpdatePreview();
    }

    private WtgEca? BuildCurrentEca()
    {
        if (_selectedDef == null) return null;
        var eca = new WtgEca
        {
            Type = _ecaType,
            Name = _selectedDef.Name,
            IsEnabled = true
        };

        for (int i = 0; i < _paramEditors.Count; i++)
        {
            var (pType, input) = _paramEditors[i];
            string val = input.Text?.Trim() ?? string.Empty;
            WtgParameterType wt = WtgParameterType.String;
            WtgEca? subFn = null;

            if (_catalog.Presets.ContainsKey(val))
            {
                wt = WtgParameterType.Preset;
            }
            else if (_project != null && _project.GlobalVariables.Any(g => g.Name.Equals(val, StringComparison.OrdinalIgnoreCase)))
            {
                wt = WtgParameterType.Variable;
            }
            else if (_catalog.Calls.TryGetValue(val, out var callDef) && callDef.ParameterCount == 0)
            {
                wt = WtgParameterType.Function;
                subFn = new WtgEca { Type = WtgEcaType.Call, Name = callDef.Name, IsEnabled = true };
            }

            eca.Parameters.Add(new WtgParameter
            {
                Type = wt,
                Value = val,
                SubFunction = subFn
            });
        }
        return eca;
    }

    private void UpdatePreview()
    {
        var eca = BuildCurrentEca();
        if (eca == null)
        {
            TxtPreview.Text = string.Empty;
            return;
        }
        TxtPreview.Text = _catalog.FormatEcaDisplayText(eca, s => _project != null ? _project.ResolveTrigStr(s) : s);
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        var eca = BuildCurrentEca();
        if (eca == null)
        {
            MessageBox.Show(this, "Seleccione una función del catálogo oficial.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ResultElement = WtgBinaryCodec.BuildGuiElementFromWtgEca(eca, _catalog, s => _project != null ? _project.ResolveTrigStr(s) : s);
        DialogResult = true;
    }
}
