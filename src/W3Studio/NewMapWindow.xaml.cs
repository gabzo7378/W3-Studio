using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using W3Studio.Services;

namespace W3Studio;

public partial class NewMapWindow : Window
{
    private static readonly int[] SupportedDimensions =
    {
        32, 64, 96, 128, 160, 192, 224, 256,
        288, 320, 352, 384, 416, 448, 480
    };

    private readonly WarcraftBaseDataService _baseDataService;
    public string CreatedMapPath { get; private set; } = string.Empty;

    public NewMapWindow(WarcraftBaseDataService baseDataService, string? war3Dir)
    {
        InitializeComponent();
        _baseDataService = baseDataService;

        foreach (int dim in SupportedDimensions)
        {
            string badge = dim > 256 ? $"{dim} (★ No-Limits JNGP)" : $"{dim}";
            CmbMapWidth.Items.Add(new ComboBoxItem { Content = badge, Tag = dim });
            CmbMapHeight.Items.Add(new ComboBoxItem { Content = badge, Tag = dim });
        }
        CmbMapWidth.SelectedIndex = 2;  // 96
        CmbMapHeight.SelectedIndex = 2; // 96

        foreach (var (code, name) in TerrainOperationsService.OfficialTilesets)
        {
            CmbTileset.Items.Add(new ComboBoxItem { Content = $"[{code}] {name}", Tag = code });
        }
        CmbTileset.SelectedIndex = 0;

        for (int layer = 0; layer <= 14; layer++)
        {
            string lbl = layer == 2 ? $"Nivel {layer} (Estándar)" : $"Nivel {layer}";
            CmbBaseCliffLayer.Items.Add(new ComboBoxItem { Content = lbl, Tag = layer });
        }
        CmbBaseCliffLayer.SelectedIndex = 2;

        string mapsDir = !string.IsNullOrWhiteSpace(war3Dir) && Directory.Exists(Path.Combine(war3Dir, "Maps"))
            ? Path.Combine(war3Dir, "Maps")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Warcraft III", "Maps");

        TxtOutputPath.Text = Path.Combine(mapsDir, "NuevoMapaW3Studio.w3m");
        UpdateDimensionSummary();
    }

    private void CmbDimensions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDimensionSummary();
    }

    private void UpdateDimensionSummary()
    {
        if (TxtDimensionsSummary == null) return;
        int w = (CmbMapWidth.SelectedItem as ComboBoxItem)?.Tag is int pw ? pw : 96;
        int h = (CmbMapHeight.SelectedItem as ComboBoxItem)?.Tag is int ph ? ph : 96;
        int total = w * h;
        bool isNoLimits = w > 256 || h > 256 || total > 65536;
        TxtDimensionsSummary.Text = isNoLimits
            ? $"★ Modo No-Limits JNGP: {w} × {h} = {total:N0} celdas (Supera el tope clásico de 256×256 — soportado en WC3 1.27b)"
            : $"Área total: {w} × {h} = {total:N0} celdas (Estándar Warcraft III)";
    }

    private void BtnBrowsePath_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Guardar Nuevo Mapa de Warcraft III",
            Filter = "Warcraft III Map (*.w3m;*.w3x)|*.w3m;*.w3x|Todos los archivos (*.*)|*.*",
            DefaultExt = ".w3m",
            FileName = Path.GetFileName(TxtOutputPath.Text)
        };

        var dir = Path.GetDirectoryName(TxtOutputPath.Text);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            dlg.InitialDirectory = dir;

        if (dlg.ShowDialog() == true)
            TxtOutputPath.Text = dlg.FileName;
    }

    private void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        string path = TxtOutputPath.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(this, "Indica la ruta donde guardar el mapa.", "Nuevo Mapa", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int cellsW = (CmbMapWidth.SelectedItem as ComboBoxItem)?.Tag is int pw ? pw : 96;
        int cellsH = (CmbMapHeight.SelectedItem as ComboBoxItem)?.Tag is int ph ? ph : 96;
        char tileset = (CmbTileset.SelectedItem as ComboBoxItem)?.Tag is char tc ? tc : 'L';
        int baseLayer = (CmbBaseCliffLayer.SelectedItem as ComboBoxItem)?.Tag is int bl ? bl : 2;

        try
        {
            var opts = new NewMapCreationOptions
            {
                FilePath = path,
                MapName = string.IsNullOrWhiteSpace(TxtMapName.Text) ? "Nuevo Mapa" : TxtMapName.Text.Trim(),
                Author = string.IsNullOrWhiteSpace(TxtAuthor.Text) ? "W3 Studio" : TxtAuthor.Text.Trim(),
                CellsWidth = cellsW,
                CellsHeight = cellsH,
                TilesetChar = tileset,
                InitialDeepWater = RadDeepWater.IsChecked == true,
                BaseCliffLayer = baseLayer
            };

            MapShadowAndMinimapService.CreateBlankMap(opts, _baseDataService);
            CreatedMapPath = path;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error creando el nuevo mapa:\n\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
