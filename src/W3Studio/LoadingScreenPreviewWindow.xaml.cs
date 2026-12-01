using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using W3Studio.Controls;
using W3Studio.Models;
using W3Studio.Services;

namespace W3Studio;

public partial class LoadingScreenPreviewWindow : Window
{
    public LoadingScreenPreviewWindow(
        MapProject project,
        BlpIconService blpService,
        string? overridePath = null,
        string? overrideTitle = null,
        string? overrideSubtitle = null,
        string? overrideBody = null)
    {
        InitializeComponent();

        var res = Wc3TooltipAndCustomKeysService.ResolveLoadingScreen(
            project, overridePath, overrideTitle, overrideSubtitle, overrideBody);

        TxtModeHeader.Text = $"MODO DETECTADO: {res.ModeLabel.ToUpperInvariant()}";
        TxtModeDetail.Text = res.ShowsPlayerPanel
            ? "Regla WC3: sin modelo custom ni campaña, el cliente muestra el panel de jugadores y war3mapPreview.tga."
            : "Regla WC3: pantalla personalizada / campaña con título, subtítulo y texto formateado con |cAARRGGBB...|r.";

        // Render WC3 colored text
        Wc3TooltipRenderer.RenderToTextBlock(TxtSimTitle, string.IsNullOrWhiteSpace(res.Title) ? "(Sin título)" : res.Title);
        Wc3TooltipRenderer.RenderToTextBlock(TxtSimSubtitle, res.Subtitle);
        TxtSimSubtitle.Visibility = string.IsNullOrWhiteSpace(res.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        Wc3TooltipRenderer.RenderToTextBlock(TxtSimBody, string.IsNullOrWhiteSpace(res.BodyText) ? "(Sin texto de carga)" : res.BodyText);

        PanelCustomText.Visibility = res.ShowsPlayerPanel && string.IsNullOrWhiteSpace(res.BodyText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (res.ShowsPlayerPanel)
        {
            PanelMultiplayer.Visibility = Visibility.Visible;
            Wc3TooltipRenderer.RenderToTextBlock(TxtMpMapName, string.IsNullOrWhiteSpace(res.MapName) ? "Mapa sin nombre" : res.MapName);
            TxtMpAuthor.Text = string.IsNullOrWhiteSpace(res.MapAuthor)
                ? res.SuggestedPlayers
                : $"por {Wc3ColorizerAndHotkeyService.StripColorTags(res.MapAuthor)} • {res.SuggestedPlayers}";
            ListSeatedPlayers.ItemsSource = res.SeatedPlayers;

            if (!string.IsNullOrWhiteSpace(res.PreviewImagePath))
            {
                var prevBmp = TryLoadMapImage(blpService, project, res.PreviewImagePath);
                if (prevBmp != null)
                {
                    ImgMapPreview.Source = prevBmp;
                    TxtNoPreviewHint.Visibility = Visibility.Collapsed;
                }
            }
        }

        var loadedAssets = new List<string>();
        bool hasQuad = !string.IsNullOrWhiteSpace(res.TopLeftPath) ||
                       !string.IsNullOrWhiteSpace(res.TopRightPath) ||
                       !string.IsNullOrWhiteSpace(res.BottomLeftPath) ||
                       !string.IsNullOrWhiteSpace(res.BottomRightPath);

        if (hasQuad)
        {
            var tl = TryLoadMapImage(blpService, project, res.TopLeftPath);
            var tr = TryLoadMapImage(blpService, project, res.TopRightPath);
            var bl = TryLoadMapImage(blpService, project, res.BottomLeftPath);
            var br = TryLoadMapImage(blpService, project, res.BottomRightPath);
            if (tl != null || tr != null || bl != null || br != null)
            {
                ImgQuadTL.Source = tl;
                ImgQuadTR.Source = tr;
                ImgQuadBL.Source = bl;
                ImgQuadBR.Source = br;
                GridQuadBackdrop.Visibility = Visibility.Visible;
                BorderDefaultBackdrop.Visibility = Visibility.Collapsed;
                loadedAssets.Add($"4-Tiles ({res.TopLeftPath ?? "-"}, {res.TopRightPath ?? "-"}, {res.BottomLeftPath ?? "-"}, {res.BottomRightPath ?? "-"})");
            }
        }
        else if (!string.IsNullOrWhiteSpace(res.SingleBackdropPath))
        {
            var single = TryLoadMapImage(blpService, project, res.SingleBackdropPath);
            if (single != null)
            {
                ImgSingleBackdrop.Source = single;
                ImgSingleBackdrop.Visibility = Visibility.Visible;
                BorderDefaultBackdrop.Visibility = Visibility.Collapsed;
                loadedAssets.Add($"Fondo: {res.SingleBackdropPath}");
            }
        }

        if (!string.IsNullOrWhiteSpace(res.PreviewImagePath))
            loadedAssets.Add($"Preview: {res.PreviewImagePath}");

        TxtAssetSummary.Text = loadedAssets.Count > 0
            ? "Recursos resueltos desde el MPQ del mapa: " + string.Join("  |  ", loadedAssets)
            : "Usando fondo predeterminado de Warcraft III (no se detectaron FullScreen.blp ni cuadrantes custom en el MPQ).";
    }

    private static ImageSource? TryLoadMapImage(BlpIconService blpService, MapProject project, string? mpqPath)
    {
        if (string.IsNullOrWhiteSpace(mpqPath))
            return null;
        try
        {
            var bmp = blpService.GetIcon(mpqPath, project);
            return ReferenceEquals(bmp, blpService.FallbackIcon) ? null : bmp;
        }
        catch
        {
            return null;
        }
    }

    private void ChkWaitForKey_Changed(object sender, RoutedEventArgs e)
    {
        bool waitKey = ChkWaitForKey.IsChecked == true;
        TxtLoadingCaption.Text = waitKey ? "PRESS ANY KEY TO CONTINUE" : "L O A D I N G . . .";
        BarFill.Width = waitKey ? 860 : 560;
    }
}
