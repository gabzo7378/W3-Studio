using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class SoundEditorWindow : Window
{
    private readonly WorkspaceSettings _settings;
    private MapProject? _project;
    private List<AudioCatalogItem> _fullCatalog = new();
    private W3SoundEntry? _selectedSound;
    private bool _suppressInspectorEvents;
    private readonly MediaPlayer _mediaPlayer = new();
    private string? _tempPreviewAudioPath;

    public Action? EmbeddedCloseHandler { get; set; }
    public event Action? SoundsUpdated;

    public SoundEditorWindow(WorkspaceSettings settings, MapProject? project)
    {
        InitializeComponent();
        _settings = settings;
        _project = project;

        foreach (var (id, name) in SoundEditorService.SoundChannels)
            CmbSndChannel.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        foreach (var eax in SoundEditorService.EaxPresets)
            CmbSndEax.Items.Add(eax);

        Closed += (_, _) => StopAndCleanupAudio();
        SetProject(project);
    }

    public void SetProject(MapProject? project)
    {
        _project = project;
        GridMapSounds.ItemsSource = _project?.Sounds;
        UpdateHeaderCount();

        _ = Task.Run(() => SoundEditorService.DiscoverAudioCatalog(_settings, _project))
            .ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    _fullCatalog = t.Result;
                    RefreshCatalogFilter();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());

        if (_project?.Sounds.Count > 0)
            GridMapSounds.SelectedIndex = 0;
        else
            LoadSoundIntoInspector(null);
    }

    private void UpdateHeaderCount()
    {
        int cnt = _project?.Sounds.Count ?? 0;
        TxtSoundHeaderSummary.Text = _project == null
            ? "Abre primero un mapa (.w3x / .w3m) para registrar variables de sonido en war3map.w3s."
            : $"Mapa actual: {_project.FileName} — {cnt} variable(s) de sonido registradas (sincronizadas con InitSounds en war3map.j).";
    }

    private void RefreshCatalogFilter()
    {
        if (LstAudioCatalog == null) return;
        string q = TxtAudioSearch?.Text?.Trim() ?? string.Empty;
        int typeIdx = CmbAudioTypeFilter?.SelectedIndex ?? 0;

        IEnumerable<AudioCatalogItem> list = _fullCatalog;
        if (typeIdx == 1) list = list.Where(i => !i.IsMusic);
        else if (typeIdx == 2) list = list.Where(i => i.IsMusic);
        else if (typeIdx == 3) list = list.Where(i => i.IsFromMapImport);

        if (!string.IsNullOrEmpty(q))
            list = list.Where(i => i.MpqPath.Contains(q, StringComparison.OrdinalIgnoreCase));

        LstAudioCatalog.ItemsSource = list.Take(1500).ToList();
    }

    private void TxtAudioSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshCatalogFilter();
    private void CmbAudioTypeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshCatalogFilter();

    private void LstAudioCatalog_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LstAudioCatalog.SelectedItem is AudioCatalogItem item)
        {
            PlayAudioByPath(item.MpqPath);
        }
    }

    private void BtnPlayPreview_Click(object sender, RoutedEventArgs e)
    {
        string? path = (LstAudioCatalog.SelectedItem as AudioCatalogItem)?.MpqPath ?? _selectedSound?.FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            TxtSoundFooterStatus.Text = "Selecciona un sonido en el catálogo o en la tabla del mapa para reproducirlo.";
            return;
        }
        PlayAudioByPath(path);
    }

    private void PlayAudioByPath(string mpqPath)
    {
        var bytes = SoundEditorService.TryExtractAudioBytes(mpqPath, _settings, _project);
        if (bytes == null || bytes.Length == 0)
        {
            TxtSoundFooterStatus.Text = $"⚠ No se encontró el flujo de audio '{mpqPath}' en los MPQ de Warcraft III ni en el mapa.";
            return;
        }

        try
        {
            StopAndCleanupAudio();
            string ext = Path.GetExtension(mpqPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".wav";
            _tempPreviewAudioPath = Path.Combine(Path.GetTempPath(), $"w3studio_snd_{Guid.NewGuid():N}{ext}");
            File.WriteAllBytes(_tempPreviewAudioPath, bytes);
            _mediaPlayer.Open(new Uri(_tempPreviewAudioPath));
            _mediaPlayer.Volume = (_selectedSound != null && _selectedSound.FilePath.Equals(mpqPath, StringComparison.OrdinalIgnoreCase))
                ? Math.Clamp(_selectedSound.Volume / 127.0, 0.05, 1.0)
                : 0.9;
            _mediaPlayer.Play();
            TxtSoundFooterStatus.Text = $"▶ Reproduciendo: {mpqPath} ({bytes.Length / 1024.0:F1} KB)";
        }
        catch (Exception ex)
        {
            TxtSoundFooterStatus.Text = $"Error al reproducir audio: {ex.Message}";
        }
    }

    private void BtnStopPreview_Click(object sender, RoutedEventArgs e)
    {
        StopAndCleanupAudio();
        TxtSoundFooterStatus.Text = "⏹ Reproducción detenida.";
    }

    private void StopAndCleanupAudio()
    {
        try
        {
            _mediaPlayer.Stop();
            _mediaPlayer.Close();
            if (!string.IsNullOrEmpty(_tempPreviewAudioPath) && File.Exists(_tempPreviewAudioPath))
                File.Delete(_tempPreviewAudioPath);
        }
        catch
        {
            // Ignore temp lock
        }
        _tempPreviewAudioPath = null;
    }

    private void BtnImportAudioFromDisk_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null)
        {
            MessageBox.Show(this, "Abre o crea un mapa primero para importar archivos de audio.", "Editor de Sonidos", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Importar Sonido o Música (.wav / .mp3)",
            Filter = "Audio Warcraft III (*.wav;*.mp3)|*.wav;*.mp3|Todos los archivos (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != true) return;

        foreach (var diskFile in dlg.FileNames)
        {
            byte[] data = File.ReadAllBytes(diskFile);
            string fileName = Path.GetFileName(diskFile);
            string mpqPath = @"war3mapImported\" + fileName;

            var existingImp = _project.Imports.FirstOrDefault(i => i.MpqPath.Equals(mpqPath, StringComparison.OrdinalIgnoreCase));
            if (existingImp != null)
            {
                existingImp.Data = data;
                existingImp.SizeBytes = data.Length;
                existingImp.IsPendingWrite = true;
                existingImp.IsDeleted = false;
            }
            else
            {
                _project.Imports.Add(new W3ImportedFile
                {
                    MpqPath = mpqPath,
                    SizeBytes = data.Length,
                    Data = data,
                    IsPendingWrite = true,
                    Status = "Nuevo audio (Pendiente guardar)"
                });
            }
            _project.RawMpqFiles[mpqPath] = data;

            bool isMp3 = fileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
            AddCatalogEntryToProject(mpqPath, asMusic: isMp3);
        }

        _fullCatalog = SoundEditorService.DiscoverAudioCatalog(_settings, _project);
        RefreshCatalogFilter();
        SoundsUpdated?.Invoke();
    }

    private void BtnAddAsSound_Click(object sender, RoutedEventArgs e)
    {
        if (LstAudioCatalog.SelectedItem is AudioCatalogItem item)
            AddCatalogEntryToProject(item.MpqPath, asMusic: false);
    }

    private void BtnAddAsMusic_Click(object sender, RoutedEventArgs e)
    {
        if (LstAudioCatalog.SelectedItem is AudioCatalogItem item)
            AddCatalogEntryToProject(item.MpqPath, asMusic: true);
    }

    private void AddCatalogEntryToProject(string mpqPath, bool asMusic)
    {
        if (_project == null)
        {
            MessageBox.Show(this, "Abre primero un mapa (.w3x / .w3m).", "Editor de Sonidos", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string varName = SoundEditorService.GenerateVariableNameFromPath(mpqPath, _project.Sounds.Select(s => s.Name));
        var entry = new W3SoundEntry
        {
            Name = varName,
            FilePath = mpqPath,
            IsMusic = asMusic,
            Channel = asMusic ? 7 : 0,
            Volume = 127,
            Pitch = 1.0f,
            FadeInRate = 10,
            FadeOutRate = 10
        };
        _project.Sounds.Add(entry);
        _project.HasSoundEdits = true;
        GridMapSounds.SelectedItem = entry;
        UpdateHeaderCount();
        SoundsUpdated?.Invoke();
        TxtSoundFooterStatus.Text = $"✔ Variable '{varName}' agregada al mapa.";
    }

    private void BtnRemoveSoundVar_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null || GridMapSounds.SelectedItem is not W3SoundEntry sel)
            return;

        _project.Sounds.Remove(sel);
        _project.HasSoundEdits = true;
        UpdateHeaderCount();
        SoundsUpdated?.Invoke();
        TxtSoundFooterStatus.Text = $"Variable '{sel.Name}' eliminada.";
    }

    private void BtnCopyJassCall_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSound == null) return;
        string code = _selectedSound.IsMusic
            ? $"call PlayMusic( {_selectedSound.Name} )"
            : $"call StartSound( {_selectedSound.Name} )";
        Clipboard.SetText(code);
        TxtSoundFooterStatus.Text = $"📋 Copiado al portapapeles: {code}";
    }

    private void BtnPlayMapAmbient_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null || string.IsNullOrWhiteSpace(_settings.Warcraft3Dir))
        {
            TxtSoundFooterStatus.Text = "Abre un mapa con carpeta de Warcraft III 1.27b configurada para escuchar el ambiente.";
            return;
        }

        string? key = _project.Regions.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.AmbientSound))?.AmbientSound;
        if (string.IsNullOrWhiteSpace(key) && _project.MapInfo != null && _project.MapInfo.GlobalWeather != War3Net.Build.Common.WeatherType.None)
            key = WarcraftBaseDataService.IntToRawcode((int)_project.MapInfo.GlobalWeather);

        if (string.IsNullOrWhiteSpace(key))
        {
            TxtSoundFooterStatus.Text = "Este mapa no tiene clima global ni sonido ambiental en regiones (war3map.w3r).";
            return;
        }

        using var mount = Wc3AssetMountService.OpenMount(_settings.Warcraft3Dir);
        var paths = SoundEditorService.ResolveAmbientSoundPaths(key, mount, _project);
        if (paths.Count == 0)
        {
            TxtSoundFooterStatus.Text = $"No se encontró sonido ambiental en Weather.slk / AmbienceSounds.slk para '{key}'.";
            return;
        }

        PlayAudioByPath(paths[0]);
    }

    private void GridMapSounds_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadSoundIntoInspector(GridMapSounds.SelectedItem as W3SoundEntry);
    }

    private void LoadSoundIntoInspector(W3SoundEntry? entry)
    {
        _selectedSound = entry;
        _suppressInspectorEvents = true;

        if (entry == null)
        {
            PnlSoundInspector.IsEnabled = false;
            TxtSndVarName.Text = string.Empty;
            TxtSndFilePath.Text = string.Empty;
            _suppressInspectorEvents = false;
            return;
        }

        PnlSoundInspector.IsEnabled = true;
        TxtSndVarName.Text = entry.Name;
        TxtSndFilePath.Text = entry.FilePath;
        SldSndVolume.Value = Math.Clamp(entry.Volume, 0, 127);
        TxtSndVolValue.Text = entry.Volume.ToString(CultureInfo.InvariantCulture);
        TxtSndPitch.Text = entry.Pitch.ToString("0.##", CultureInfo.InvariantCulture);
        TxtSndFadeIn.Text = entry.FadeInRate.ToString(CultureInfo.InvariantCulture);
        TxtSndFadeOut.Text = entry.FadeOutRate.ToString(CultureInfo.InvariantCulture);

        CmbSndChannel.SelectedIndex = Math.Clamp(entry.Channel, 0, CmbSndChannel.Items.Count - 1);
        CmbSndEax.SelectedItem = SoundEditorService.EaxPresets.Contains(entry.EaxSetting) ? entry.EaxSetting : "DefaultEAXON";

        ChkSndMusic.IsChecked = entry.IsMusic;
        ChkSndLooping.IsChecked = entry.Looping;
        ChkSnd3D.IsChecked = entry.Is3DSound;
        ChkSndStopOut.IsChecked = entry.StopWhenOutOfRange;

        TxtSndMinDist.Text = entry.MinDistance.ToString("0.#", CultureInfo.InvariantCulture);
        TxtSndMaxDist.Text = entry.MaxDistance.ToString("0.#", CultureInfo.InvariantCulture);
        TxtSndCutoff.Text = entry.DistanceCutoff.ToString("0.#", CultureInfo.InvariantCulture);
        TxtSndConeIn.Text = entry.ConeAngleInside.ToString("0.#", CultureInfo.InvariantCulture);
        TxtSndConeOut.Text = entry.ConeAngleOutside.ToString("0.#", CultureInfo.InvariantCulture);
        TxtSndConeVol.Text = entry.ConeOutsideVolume.ToString(CultureInfo.InvariantCulture);
        TxtSndPitchVar.Text = entry.PitchVariance.ToString("0.##", CultureInfo.InvariantCulture);
        TxtSndConeX.Text = entry.ConeOrientationX.ToString("0.##", CultureInfo.InvariantCulture);
        TxtSndConeY.Text = entry.ConeOrientationY.ToString("0.##", CultureInfo.InvariantCulture);
        TxtSndConeZ.Text = entry.ConeOrientationZ.ToString("0.##", CultureInfo.InvariantCulture);
        Pnl3DDistances.IsEnabled = entry.Is3DSound && !entry.IsMusic;

        _suppressInspectorEvents = false;
    }

    private void SldSndVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtSndVolValue != null)
            TxtSndVolValue.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        if (_suppressInspectorEvents || _selectedSound == null) return;
        _selectedSound.Volume = (int)Math.Round(e.NewValue);
        MarkDirty();
    }

    private void InspectorField_Changed(object sender, RoutedEventArgs e) => CommitInspectorToSelected();
    private void InspectorCombo_Changed(object sender, SelectionChangedEventArgs e) => CommitInspectorToSelected();
    private void InspectorCheck_Changed(object sender, RoutedEventArgs e) => CommitInspectorToSelected();

    private void CommitInspectorToSelected()
    {
        if (_suppressInspectorEvents || _selectedSound == null) return;
        var inv = CultureInfo.InvariantCulture;

        _selectedSound.Name = SoundEditorService.NormalizeSoundVariableName(TxtSndVarName.Text);
        TxtSndVarName.Text = _selectedSound.Name;
        _selectedSound.FilePath = TxtSndFilePath.Text.Trim().Replace('/', '\\');

        if (float.TryParse(TxtSndPitch.Text.Replace(',', '.'), NumberStyles.Float, inv, out float pitch))
            _selectedSound.Pitch = Math.Clamp(pitch, 0.1f, 4.0f);
        if (int.TryParse(TxtSndFadeIn.Text.Trim(), NumberStyles.Integer, inv, out int fi))
            _selectedSound.FadeInRate = Math.Max(0, fi);
        if (int.TryParse(TxtSndFadeOut.Text.Trim(), NumberStyles.Integer, inv, out int fo))
            _selectedSound.FadeOutRate = Math.Max(0, fo);

        if (CmbSndChannel.SelectedItem is ComboBoxItem { Tag: int ch })
            _selectedSound.Channel = ch;
        if (CmbSndEax.SelectedItem is string eax)
            _selectedSound.EaxSetting = eax;

        _selectedSound.IsMusic = ChkSndMusic.IsChecked == true;
        _selectedSound.Looping = ChkSndLooping.IsChecked == true;
        _selectedSound.Is3DSound = ChkSnd3D.IsChecked == true;
        _selectedSound.StopWhenOutOfRange = ChkSndStopOut.IsChecked == true;

        if (float.TryParse(TxtSndMinDist.Text.Replace(',', '.'), NumberStyles.Float, inv, out float minD))
            _selectedSound.MinDistance = Math.Max(0f, minD);
        if (float.TryParse(TxtSndMaxDist.Text.Replace(',', '.'), NumberStyles.Float, inv, out float maxD))
            _selectedSound.MaxDistance = Math.Max(100f, maxD);
        if (float.TryParse(TxtSndCutoff.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cutD))
            _selectedSound.DistanceCutoff = Math.Max(100f, cutD);
        if (float.TryParse(TxtSndConeIn.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cIn))
            _selectedSound.ConeAngleInside = Math.Clamp(cIn, 0f, 360f);
        if (float.TryParse(TxtSndConeOut.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cOut))
            _selectedSound.ConeAngleOutside = Math.Clamp(cOut, 0f, 360f);
        if (int.TryParse(TxtSndConeVol.Text.Trim(), NumberStyles.Integer, inv, out int cVol))
            _selectedSound.ConeOutsideVolume = Math.Clamp(cVol, 0, 127);
        if (float.TryParse(TxtSndPitchVar.Text.Replace(',', '.'), NumberStyles.Float, inv, out float pVar))
            _selectedSound.PitchVariance = Math.Clamp(pVar, 0f, 4f);
        if (float.TryParse(TxtSndConeX.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cx))
            _selectedSound.ConeOrientationX = cx;
        if (float.TryParse(TxtSndConeY.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cy))
            _selectedSound.ConeOrientationY = cy;
        if (float.TryParse(TxtSndConeZ.Text.Replace(',', '.'), NumberStyles.Float, inv, out float cz))
            _selectedSound.ConeOrientationZ = cz;

        Pnl3DDistances.IsEnabled = _selectedSound.Is3DSound && !_selectedSound.IsMusic;
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (_project == null) return;
        _project.HasSoundEdits = true;
        SoundsUpdated?.Invoke();
    }

    private void BtnSyncNow_Click(object sender, RoutedEventArgs e)
    {
        if (_project == null) return;
        CommitInspectorToSelected();
        SoundEditorService.SyncSoundsToW3sAndJass(_project);
        _project.HasSoundEdits = true;
        SoundsUpdated?.Invoke();
        TxtSoundFooterStatus.Text = $"✔ war3map.w3s y función InitSounds() sincronizados en '{_project.FileName}'.";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        StopAndCleanupAudio();
        if (EmbeddedCloseHandler != null)
            EmbeddedCloseHandler();
        else
            Close();
    }
}
