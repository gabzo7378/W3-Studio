using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class NewCustomObjectWindow : Window
{
    private readonly W3ObjectCategory _category;
    private readonly string _baseRawcode;
    private readonly string _suggestedRawcode;
    private readonly char _defaultPrefix;
    private readonly HashSet<string> _usedRawcodes;

    private static readonly Brush ValidBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0xA0, 0x43));
    private static readonly Brush InvalidBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x4B, 0x4B));

    public string ObjectName => TxtObjectName.Text.Trim();
    public string CustomRawcode => TxtRawcode.Text.Trim();

    public NewCustomObjectWindow(
        W3ObjectCategory category,
        string baseRawcode,
        string baseDisplayName,
        string suggestedRawcode,
        IEnumerable<string> usedRawcodes)
    {
        _category = category;
        _baseRawcode = baseRawcode;
        _suggestedRawcode = suggestedRawcode;
        _defaultPrefix = ObjectEditorHelper.ResolveCustomRawcodePrefix(category, baseRawcode);
        _usedRawcodes = new HashSet<string>(usedRawcodes, StringComparer.Ordinal);

        InitializeComponent();

        bool isHero = category == W3ObjectCategory.Units &&
                      UnitPaletteFilterHelper.IsHeroUnit(category, baseRawcode, baseRawcode);

        TxtBaseInfo.Text = $"Categoría: {category}  •  Base: [{baseRawcode}] {baseDisplayName}";
        TxtObjectName.Text = $"{baseDisplayName} (Custom)";
        TxtRawcode.Text = suggestedRawcode;
        TxtRawcodeHint.Text = isHero
            ? "Héroe: inicia con MAYÚSCULA (ej. H000)."
            : "Unidad/Objeto: 4 caracteres ASCII.";

        ValidateLive();
        TxtObjectName.Focus();
        TxtObjectName.SelectAll();
    }

    private void TxtRawcode_TextChanged(object sender, TextChangedEventArgs e)
    {
        ValidateLive();
    }

    private void BtnSuggestedRawcode_Click(object sender, RoutedEventArgs e)
    {
        TxtRawcode.Text = ObjectEditorHelper.GenerateNextFreeRawcode(_defaultPrefix, _usedRawcodes);
        TxtRawcode.Focus();
        TxtRawcode.SelectAll();
    }

    private void BtnNextSeriesRawcode_Click(object sender, RoutedEventArgs e)
    {
        TxtRawcode.Text = ObjectEditorHelper.GenerateNextInSeriesRawcode(TxtRawcode.Text, _defaultPrefix, _usedRawcodes);
        TxtRawcode.Focus();
        TxtRawcode.SelectAll();
    }

    private bool ValidateLive()
    {
        var (ok, err) = ObjectEditorHelper.ValidateCustomRawcode(CustomRawcode, _category, _baseRawcode, _usedRawcodes);
        if (ok)
        {
            TxtValidationError.Foreground = ValidBrush;
            TxtValidationError.Text = $"✓ Rawcode '{CustomRawcode}' disponible y válido.";
        }
        else
        {
            TxtValidationError.Foreground = InvalidBrush;
            TxtValidationError.Text = $"✗ {err}";
        }
        BtnCreate.IsEnabled = ok;
        return ok;
    }

    private void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateLive())
            return;
        if (string.IsNullOrWhiteSpace(ObjectName))
        {
            MessageBox.Show(this, "Ingresa un nombre para el nuevo objeto.", "Nuevo Objeto", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ObjectEditorHelper.RememberCreatedRawcode(CustomRawcode);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

