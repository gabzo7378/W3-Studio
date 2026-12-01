using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using War3Net.Build.Info;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class CampaignEditorWindow : Window
{
    private readonly WorkspaceSettings _settings;
    private readonly Func<string, Task>? _openMapInMainEditorCallback;
    private readonly Func<Task<string?>>? _saveAndGetActiveMapPathCallback;
    private W3CampaignProject _campaign;

    public Action? EmbeddedCloseHandler { get; set; }

    public CampaignEditorWindow(
        WorkspaceSettings settings,
        Func<string, Task>? openMapInMainEditorCallback = null,
        Func<Task<string?>>? saveAndGetActiveMapPathCallback = null)
    {
        InitializeComponent();
        _settings = settings;
        _openMapInMainEditorCallback = openMapInMainEditorCallback;
        _saveAndGetActiveMapPathCallback = saveAndGetActiveMapPathCallback;
        _campaign = CampaignService.CreateBlankCampaign();
        LoadCampaignIntoUi();
    }

    public void OpenCampaignFromFile(string filePath)
    {
        _campaign = CampaignService.LoadCampaign(filePath);
        LoadCampaignIntoUi();
        TxtCampaignStatus.Text = $"📂 Campaña cargada: {_campaign.Chapters.Count} capítulo(s) y {_campaign.ExtraMpqFiles.Count} archivo(s) compartidos.";
    }

    private void LoadCampaignIntoUi()
    {
        TxtCampaignHeaderPath.Text = string.IsNullOrWhiteSpace(_campaign.FilePath)
            ? "[Nueva Campaña sin guardar]"
            : _campaign.FilePath;

        TxtCampName.Text = _campaign.CampaignName;
        TxtCampDifficulty.Text = _campaign.Difficulty;
        TxtCampAuthor.Text = _campaign.Author;
        TxtCampDesc.Text = _campaign.Description;
        TxtCampBgIndex.Text = _campaign.BackgroundScreenNumber.ToString();
        TxtCampCustomBg.Text = _campaign.CustomBackgroundPath;
        ChkCampVarDiff.IsChecked = _campaign.VariableDifficulty;
        ChkCampExpansion.IsChecked = _campaign.RequiresExpansion;

        CmbCampRace.SelectedIndex = _campaign.Race switch
        {
            CampaignRace.Orc => 1,
            CampaignRace.Undead => 2,
            CampaignRace.NightElf => 3,
            _ => 0
        };

        GridChapters.ItemsSource = _campaign.Chapters;
    }

    private void PullUiIntoCampaign()
    {
        _campaign.CampaignName = TxtCampName.Text.Trim();
        _campaign.Difficulty = TxtCampDifficulty.Text.Trim();
        _campaign.Author = TxtCampAuthor.Text.Trim();
        _campaign.Description = TxtCampDesc.Text;
        _campaign.BackgroundScreenNumber = int.TryParse(TxtCampBgIndex.Text.Trim(), out int bg) ? bg : 0;
        _campaign.CustomBackgroundPath = TxtCampCustomBg.Text.Trim();
        _campaign.VariableDifficulty = ChkCampVarDiff.IsChecked == true;
        _campaign.RequiresExpansion = ChkCampExpansion.IsChecked == true;
        _campaign.Race = CmbCampRace.SelectedIndex switch
        {
            1 => CampaignRace.Orc,
            2 => CampaignRace.Undead,
            3 => CampaignRace.NightElf,
            _ => CampaignRace.Human
        };
    }

    private void BtnNewCampaign_Click(object sender, RoutedEventArgs e)
    {
        _campaign = CampaignService.CreateBlankCampaign();
        LoadCampaignIntoUi();
        TxtCampaignStatus.Text = "Nueva campaña en blanco inicializada.";
    }

    private void BtnOpenCampaign_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Abrir Campaña de Warcraft III (.w3n)",
            Filter = "Campaña Warcraft III (*.w3n)|*.w3n|Todos los archivos (*.*)|*.*",
            InitialDirectory = Directory.Exists(Path.Combine(_settings.Warcraft3Dir, "Campaigns"))
                ? Path.Combine(_settings.Warcraft3Dir, "Campaigns")
                : _settings.DefaultMapsDir
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            OpenCampaignFromFile(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error al abrir la campaña:\n{ex.Message}", "Error .w3n", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnSaveCampaign_Click(object sender, RoutedEventArgs e)
    {
        PullUiIntoCampaign();
        string targetPath = _campaign.FilePath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            string campDir = Path.Combine(_settings.Warcraft3Dir, "Campaigns");
            var dlg = new SaveFileDialog
            {
                Title = "Guardar Campaña de Warcraft III (.w3n)",
                Filter = "Campaña Warcraft III (*.w3n)|*.w3n",
                DefaultExt = ".w3n",
                FileName = "MiCampana.w3n",
                InitialDirectory = Directory.Exists(campDir) ? campDir : _settings.DefaultMapsDir
            };
            if (dlg.ShowDialog(this) != true) return;
            targetPath = dlg.FileName;
        }

        try
        {
            CampaignService.SaveCampaign(_campaign, targetPath);
            TxtCampaignHeaderPath.Text = _campaign.FilePath;
            TxtCampaignStatus.Text = $"✔ Campaña guardada correctamente en '{targetPath}' ({_campaign.Chapters.Count} capítulos).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Error guardando campaña:\n{ex.Message}", "Error .w3n", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnAddMapFromDisk_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Seleccionar Mapa(s) para Incrustar en la Campaña",
            Filter = "Mapas Warcraft III (*.w3x;*.w3m)|*.w3x;*.w3m",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != true) return;

        foreach (var path in dlg.FileNames)
        {
            byte[] bytes = File.ReadAllBytes(path);
            string fileName = Path.GetFileName(path);
            int num = _campaign.Chapters.Count + 1;
            _campaign.Chapters.Add(new W3CampaignChapterEntry
            {
                ChapterTitle = $"Capítulo {num}",
                MapTitle = Path.GetFileNameWithoutExtension(path),
                MapFileName = fileName,
                VisibleInitially = num == 1,
                MapBytes = bytes
            });
        }
        TxtCampaignStatus.Text = $"Se añadieron {dlg.FileNames.Length} mapa(s) a la campaña.";
    }

    private async void BtnAddCurrentEditorMap_Click(object sender, RoutedEventArgs e)
    {
        if (_saveAndGetActiveMapPathCallback == null) return;
        string? savedPath = await _saveAndGetActiveMapPathCallback();
        if (string.IsNullOrWhiteSpace(savedPath) || !File.Exists(savedPath))
        {
            MessageBox.Show(this, "No hay ningún mapa abierto o guardado actualmente en el editor principal.", "Campaña", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int num = _campaign.Chapters.Count + 1;
        _campaign.Chapters.Add(new W3CampaignChapterEntry
        {
            ChapterTitle = $"Capítulo {num}",
            MapTitle = Path.GetFileNameWithoutExtension(savedPath),
            MapFileName = Path.GetFileName(savedPath),
            VisibleInitially = num == 1,
            MapBytes = File.ReadAllBytes(savedPath)
        });
        TxtCampaignStatus.Text = $"✔ Mapa activo '{Path.GetFileName(savedPath)}' incrustado como Capítulo {num}.";
    }

    private void BtnMoveChapterUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = GridChapters.SelectedIndex;
        if (idx <= 0) return;
        _campaign.Chapters.Move(idx, idx - 1);
        GridChapters.SelectedIndex = idx - 1;
    }

    private void BtnMoveChapterDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = GridChapters.SelectedIndex;
        if (idx < 0 || idx >= _campaign.Chapters.Count - 1) return;
        _campaign.Chapters.Move(idx, idx + 1);
        GridChapters.SelectedIndex = idx + 1;
    }

    private void BtnRemoveChapter_Click(object sender, RoutedEventArgs e)
    {
        if (GridChapters.SelectedItem is W3CampaignChapterEntry ch)
            _campaign.Chapters.Remove(ch);
    }

    private void GridChapters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private async void BtnOpenSelectedMapInEditor_Click(object sender, RoutedEventArgs e)
    {
        if (GridChapters.SelectedItem is not W3CampaignChapterEntry ch)
        {
            MessageBox.Show(this, "Selecciona primero un capítulo en la tabla.", "Editar Mapa de Campaña", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_openMapInMainEditorCallback == null)
            return;

        try
        {
            string extractedPath = CampaignService.ExtractChapterMapToTempWorkspace(_campaign, ch);
            await _openMapInMainEditorCallback(extractedPath);
            TxtCampaignStatus.Text = $"🗺 Mapa '{ch.MapFileName}' abierto en W3 Studio. Tras editarlo, pulsa 'Actualizar Capítulo con el Mapa Abierto'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo extraer el mapa:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnSyncBackCurrentEditorMap_Click(object sender, RoutedEventArgs e)
    {
        if (GridChapters.SelectedItem is not W3CampaignChapterEntry ch)
        {
            MessageBox.Show(this, "Selecciona primero el capítulo que deseas actualizar.", "Actualizar Capítulo", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_saveAndGetActiveMapPathCallback == null)
            return;

        string? savedPath = await _saveAndGetActiveMapPathCallback();
        if (string.IsNullOrWhiteSpace(savedPath) || !File.Exists(savedPath))
            return;

        ch.MapBytes = File.ReadAllBytes(savedPath);
        TxtCampaignStatus.Text = $"🔄 Capítulo '{ch.MapTitle}' actualizado con la última compilación de '{Path.GetFileName(savedPath)}' (pulsa Guardar Campaña .w3n).";
    }

    private void BtnExtractSelectedMap_Click(object sender, RoutedEventArgs e)
    {
        if (GridChapters.SelectedItem is not W3CampaignChapterEntry ch || ch.MapBytes == null)
            return;

        var dlg = new SaveFileDialog
        {
            Title = "Extraer Mapa de la Campaña",
            Filter = "Mapa Warcraft III (*.w3x;*.w3m)|*.w3x;*.w3m",
            FileName = ch.MapFileName
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllBytes(dlg.FileName, ch.MapBytes);
            TxtCampaignStatus.Text = $"📤 Mapa extraído a '{dlg.FileName}'.";
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (EmbeddedCloseHandler != null)
            EmbeddedCloseHandler();
        else
            Close();
    }
}
