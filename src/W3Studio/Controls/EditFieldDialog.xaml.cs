using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using War3Net.Build.Object;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio.Controls;

public partial class EditFieldDialog : Window
{
    private readonly W3ObjectField _field;
    private readonly W3ObjectEntry _entry;
    private readonly bool _allowOutOfRange;

    public string NewValue { get; private set; } = string.Empty;

    public EditFieldDialog(W3ObjectEntry entry, W3ObjectField field, bool allowOutOfRange = false)
    {
        InitializeComponent();
        _entry = entry;
        _field = field;
        _allowOutOfRange = allowOutOfRange;

        Title = allowOutOfRange
            ? $"[Shift+Enter — Sin Límites] Editar {field.FieldName} — {entry.Name} [{entry.Rawcode}]"
            : $"Editar {field.FieldName} — {entry.Name} [{entry.Rawcode}]";
        TxtFieldHeader.Text = field.DisplayFieldTitle;
        TxtFieldSub.Text = $"Campo: {field.FieldId} • Tipo: {field.DataType} • Objeto: {entry.Name} [{entry.Rawcode}]";

        InitializeEditorMode();
    }

    private void InitializeEditorMode()
    {
        // 1. Si el campo tiene opciones predefinidas (ComboBox)
        if (_field.Choices != null && _field.Choices.Count > 0)
        {
            PnlChoice.Visibility = Visibility.Visible;
            PnlNumeric.Visibility = Visibility.Collapsed;
            PnlString.Visibility = Visibility.Collapsed;

            CmbChoice.ItemsSource = _field.Choices;
            CmbChoice.DisplayMemberPath = nameof(FieldChoiceOption.DisplayText);

            // Seleccionar el valor actual
            var currentVal = _field.ResolvedValue.Trim();
            var matched = _field.Choices.FirstOrDefault(c =>
                c.Value.Equals(currentVal, StringComparison.OrdinalIgnoreCase) ||
                c.DisplayText.Contains(currentVal, StringComparison.OrdinalIgnoreCase));

            CmbChoice.SelectedItem = matched ?? _field.Choices[0];

            Loaded += (_, _) =>
            {
                CmbChoice.Focus();
            };

            CmbChoice.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    BtnOk_Click(s, e);
                }
            };
            return;
        }

        // 2. Si el campo es numérico entero (Int)
        if (_field.DataType == ObjectDataType.Int)
        {
            PnlChoice.Visibility = Visibility.Collapsed;
            PnlNumeric.Visibility = Visibility.Visible;
            PnlString.Visibility = Visibility.Collapsed;

            TxtNumericLabel.Text = "Introduce un valor entero:";
            var min = _field.MinInt ?? int.MinValue;
            var max = _field.MaxInt ?? int.MaxValue;
            TxtNumericRange.Text = _allowOutOfRange
                ? $"⚡ Modo Shift+Enter (WE 1.27b): valores negativos y fuera de rango permitidos (SLK normal: [{min} .. {max}])"
                : (min == int.MinValue && max == int.MaxValue)
                    ? "Intervalo: Cualquier número entero de 32 bits (usa Shift+Enter para saltar límites)"
                    : $"Intervalo válido (*MetaData.slk): [{min} .. {max}] • Mantén Shift al abrir para saltar límites";

            TxtNumericValue.Text = _field.ResolvedValue;

            Loaded += (_, _) =>
            {
                TxtNumericValue.Focus();
                TxtNumericValue.SelectAll();
            };

            TxtNumericValue.PreviewKeyDown += NumericPreviewKeyDown;
            return;
        }

        // 3. Si el campo es numérico real (Real / Unreal)
        if (_field.DataType is ObjectDataType.Real or ObjectDataType.Unreal)
        {
            PnlChoice.Visibility = Visibility.Collapsed;
            PnlNumeric.Visibility = Visibility.Visible;
            PnlString.Visibility = Visibility.Collapsed;

            TxtNumericLabel.Text = $"Introduce un valor decimal (hasta {_field.DecimalPlaces} decimales):";
            var min = _field.MinReal ?? (_field.DataType == ObjectDataType.Unreal ? 0.0 : -1000000.0);
            var max = _field.MaxReal ?? 1000000.0;
            TxtNumericRange.Text = _allowOutOfRange
                ? $"⚡ Modo Shift+Enter (WE 1.27b): valores negativos y fuera de rango permitidos (SLK normal: [{min.ToString("0.##", CultureInfo.InvariantCulture)} .. {max.ToString("0.##", CultureInfo.InvariantCulture)}])"
                : $"Intervalo válido (*MetaData.slk): [{min.ToString("0.##", CultureInfo.InvariantCulture)} .. {max.ToString("0.##", CultureInfo.InvariantCulture)}] • Mantén Shift al abrir para saltar límites";

            TxtNumericValue.Text = _field.ResolvedValue;

            Loaded += (_, _) =>
            {
                TxtNumericValue.Focus();
                TxtNumericValue.SelectAll();
            };

            TxtNumericValue.PreviewKeyDown += NumericPreviewKeyDown;
            return;
        }

        // 4. Modo String / Texto libre con Colorizer integrado
        PnlChoice.Visibility = Visibility.Collapsed;
        PnlNumeric.Visibility = Visibility.Collapsed;
        PnlString.Visibility = Visibility.Visible;
        Height = 420;
        MinHeight = 330;

        BuildQuickColorToolbar();
        TxtValue.Text = _field.ResolvedValue;
        Wc3TooltipRenderer.RenderToTextBlock(TxtStringLivePreview, TxtValue.Text);

        Loaded += (_, _) =>
        {
            TxtValue.Focus();
            TxtValue.SelectAll();
        };

        TxtValue.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                e.Handled = true;
                BtnOk_Click(s, e);
            }
        };
    }

    private void TxtValue_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtStringLivePreview != null)
            Wc3TooltipRenderer.RenderToTextBlock(TxtStringLivePreview, TxtValue.Text);
    }

    private void BuildQuickColorToolbar()
    {
        if (PnlQuickColors.Children.Count > 0)
            return;

        foreach (var (name, hex, color) in Wc3ColorizerAndHotkeyService.OfficialWc3Palette)
        {
            var captured = color;
            var swatchBtn = new Button
            {
                Width = 20,
                Height = 20,
                Margin = new Thickness(0, 0, 3, 2),
                Padding = new Thickness(0),
                Background = new SolidColorBrush(captured),
                BorderBrush = Brushes.DimGray,
                BorderThickness = new Thickness(1),
                ToolTip = $"Colorear con {name} (|cff{hex}...|r)"
            };
            swatchBtn.Click += (_, _) =>
            {
                if (TxtValue.SelectionLength > 0)
                {
                    ReplaceStringSelection(Wc3ColorizerAndHotkeyService.WrapWithColor(
                        Wc3ColorizerAndHotkeyService.StripColorTags(TxtValue.SelectedText), captured));
                }
                else if (!string.IsNullOrEmpty(TxtValue.Text))
                {
                    TxtValue.Text = Wc3ColorizerAndHotkeyService.WrapWithColor(
                        Wc3ColorizerAndHotkeyService.StripColorTags(TxtValue.Text), captured);
                }
                TxtValue.Focus();
            };
            PnlQuickColors.Children.Add(swatchBtn);
        }

        var btnGrad = new Button
        {
            Content = "🌈 Degradado",
            Height = 20,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(4, 0, 3, 2),
            FontSize = 10.5,
            ToolTip = "Aplicar degradado Dorado → Naranja sobre la selección o el texto completo"
        };
        btnGrad.Click += (_, _) =>
        {
            var c1 = Color.FromRgb(0xFF, 0xCC, 0x00);
            var c2 = Color.FromRgb(0xFF, 0x66, 0x00);
            if (TxtValue.SelectionLength > 0)
                ReplaceStringSelection(Wc3ColorizerAndHotkeyService.ApplyGradient(TxtValue.SelectedText, c1, c2));
            else if (!string.IsNullOrEmpty(TxtValue.Text))
                TxtValue.Text = Wc3ColorizerAndHotkeyService.ApplyGradient(TxtValue.Text, c1, c2);
            TxtValue.Focus();
        };
        PnlQuickColors.Children.Add(btnGrad);

        var btnClean = new Button
        {
            Content = "🧹 Limpiar |c",
            Height = 20,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(0, 0, 3, 2),
            FontSize = 10.5,
            ToolTip = "Quitar etiquetas de color |cAARRGGBB y |r"
        };
        btnClean.Click += (_, _) =>
        {
            if (TxtValue.SelectionLength > 0)
                ReplaceStringSelection(Wc3ColorizerAndHotkeyService.StripColorTags(TxtValue.SelectedText));
            else
                TxtValue.Text = Wc3ColorizerAndHotkeyService.StripColorTags(TxtValue.Text);
            TxtValue.Focus();
        };
        PnlQuickColors.Children.Add(btnClean);

        var btnNewline = new Button
        {
            Content = "|n",
            Height = 20,
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(0, 0, 0, 2),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10.5,
            ToolTip = "Insertar salto de línea de Warcraft III (|n)"
        };
        btnNewline.Click += (_, _) =>
        {
            ReplaceStringSelection("|n");
            TxtValue.Focus();
        };
        PnlQuickColors.Children.Add(btnNewline);
    }

    private void ReplaceStringSelection(string replacement)
    {
        int start = TxtValue.SelectionStart;
        int len = TxtValue.SelectionLength;
        string cur = TxtValue.Text ?? string.Empty;
        TxtValue.Text = cur.Substring(0, start) + replacement + cur.Substring(start + len);
        TxtValue.SelectionStart = start + replacement.Length;
        TxtValue.SelectionLength = 0;
    }

    private void NumericPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            BtnOk_Click(sender, e);
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            BtnSpinUp_Click(sender, e);
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            BtnSpinDown_Click(sender, e);
        }
    }

    private void TxtNumericValue_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ValidateNumericInput();
    }

    public static bool ValidateNumericValue(
        ObjectDataType dataType,
        string rawText,
        int? minInt,
        int? maxInt,
        double? minReal,
        double? maxReal,
        bool allowOutOfRange,
        out string errorMessage)
    {
        errorMessage = string.Empty;
        var text = (rawText ?? string.Empty).Trim().Replace(',', '.');
        if (string.IsNullOrEmpty(text))
        {
            errorMessage = "El valor no puede estar vacío.";
            return false;
        }

        if (dataType == ObjectDataType.Int)
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
            {
                errorMessage = "Introduce un número entero válido (sin letras ni decimales).";
                return false;
            }

            if (!allowOutOfRange)
            {
                var min = minInt ?? int.MinValue;
                var max = maxInt ?? int.MaxValue;
                if (intVal < min || intVal > max)
                {
                    errorMessage = $"El valor debe estar dentro del intervalo [{min} .. {max}] (usa Shift+Enter para saltar límites).";
                    return false;
                }
            }
            return true;
        }

        if (dataType is ObjectDataType.Real or ObjectDataType.Unreal)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var realVal) ||
                double.IsNaN(realVal) || double.IsInfinity(realVal))
            {
                errorMessage = "Introduce un número decimal válido.";
                return false;
            }

            if (!allowOutOfRange)
            {
                var min = minReal ?? (dataType == ObjectDataType.Unreal ? 0.0 : -1000000.0);
                var max = maxReal ?? 1000000.0;
                if (realVal < min || realVal > max)
                {
                    errorMessage = $"El valor debe estar dentro del intervalo [{min.ToString("0.##", CultureInfo.InvariantCulture)} .. {max.ToString("0.##", CultureInfo.InvariantCulture)}] (usa Shift+Enter para saltar límites).";
                    return false;
                }
            }
            return true;
        }

        return true;
    }

    private bool ValidateNumericInput()
    {
        if (TxtNumericError == null || BtnOk == null) return false;

        bool ok = ValidateNumericValue(
            _field.DataType,
            TxtNumericValue.Text,
            _field.MinInt,
            _field.MaxInt,
            _field.MinReal,
            _field.MaxReal,
            _allowOutOfRange,
            out var error);

        if (!ok)
        {
            TxtNumericError.Text = error;
            TxtNumericError.Visibility = Visibility.Visible;
            BtnOk.IsEnabled = false;
            return false;
        }

        TxtNumericError.Visibility = Visibility.Collapsed;
        BtnOk.IsEnabled = true;
        return true;
    }

    private void BtnSpinUp_Click(object sender, RoutedEventArgs e)
    {
        AdjustNumericValue(1);
    }

    private void BtnSpinDown_Click(object sender, RoutedEventArgs e)
    {
        AdjustNumericValue(-1);
    }

    private void AdjustNumericValue(int direction)
    {
        var text = TxtNumericValue.Text.Trim().Replace(',', '.');
        if (_field.DataType == ObjectDataType.Int)
        {
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val);
            var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
            val += direction * step;
            if (!_allowOutOfRange)
            {
                var min = _field.MinInt ?? int.MinValue;
                var max = _field.MaxInt ?? int.MaxValue;
                if (val < min) val = min;
                if (val > max) val = max;
            }
            TxtNumericValue.Text = val.ToString();
        }
        else if (_field.DataType is ObjectDataType.Real or ObjectDataType.Unreal)
        {
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val);
            var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1.0 : 0.1;
            val += direction * step;
            if (!_allowOutOfRange)
            {
                var min = _field.MinReal ?? (_field.DataType == ObjectDataType.Unreal ? 0.0 : -1000000.0);
                var max = _field.MaxReal ?? 1000000.0;
                if (val < min) val = min;
                if (val > max) val = max;
            }
            TxtNumericValue.Text = Math.Round(val, _field.DecimalPlaces).ToString($"F{_field.DecimalPlaces}", CultureInfo.InvariantCulture);
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        // 1. Modo Opciones desplegables
        if (_field.Choices != null && _field.Choices.Count > 0)
        {
            if (CmbChoice.SelectedItem is FieldChoiceOption opt)
            {
                NewValue = opt.Value;
            }
            else
            {
                NewValue = CmbChoice.Text;
            }
            DialogResult = true;
            Close();
            return;
        }

        // 2. Modo Numérico
        if (_field.DataType is ObjectDataType.Int or ObjectDataType.Real or ObjectDataType.Unreal)
        {
            if (!ValidateNumericInput())
                return;

            var text = TxtNumericValue.Text.Trim().Replace(',', '.');
            if (_field.DataType == ObjectDataType.Int)
            {
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                {
                    NewValue = intVal.ToString(CultureInfo.InvariantCulture);
                    DialogResult = true;
                    Close();
                    return;
                }
            }
            else if (_field.DataType is ObjectDataType.Real or ObjectDataType.Unreal)
            {
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var realVal))
                {
                    realVal = Math.Round(realVal, _field.DecimalPlaces);
                    NewValue = realVal.ToString("0.##", CultureInfo.InvariantCulture);
                    DialogResult = true;
                    Close();
                    return;
                }
            }
            return;
        }

        // 3. Modo Texto libre
        NewValue = TxtValue.Text;
        DialogResult = true;
        Close();
    }
}
