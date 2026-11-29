using AnimeBatch.App.Services;
using AnimeBatch.App.ViewModels;
using AnimeBatch.Core.Models;
using AnimeBatch.Core.Queueing;
using AnimeBatch.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Windows.Storage.Pickers;
using XamlLine = Microsoft.UI.Xaml.Shapes.Line;
using XamlPolygon = Microsoft.UI.Xaml.Shapes.Polygon;
using XamlPolyline = Microsoft.UI.Xaml.Shapes.Polyline;
using XamlRectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace AnimeBatch.App.Views;

public sealed partial class EpisodesPage : Page
{
    // Defaults aplicados quando a série não tem cadastro (e usados pra cadastrá-la)
    private const int DefaultEpisodeKbps = 500;
    private const int DefaultOpeningKbps = 1500;
    private const int DefaultEndingKbps = 500;

    /// <summary>Áudio de saída (AAC) — base da estimativa de tamanho de áudio.</summary>
    private const int AudioKbps = 160;

    // ObservableCollection: trocar de pasta dá Clear()+Add() e a lista PRECISA avisar a UI.
    // Com List<T> comum o ListView não rebind (mesma instância no ItemsSource = no-op) e
    // continuava exibindo os arquivos da pasta antiga com o rótulo da nova.
    private readonly ObservableCollection<EpisodeViewModel> _episodes = [];
    private EpisodeViewModel? _selected;
    private NotifyCollectionChangedEventHandler? _chaptersChangedHandler;
    private CodecEncodeConfig? _codecCfg;
    private string? _codecCfgFor;
    // keywords do episódio selecionado (vem da sonda) — classificação ao digitar nos modais
    private IReadOnlyList<KeywordRule> _keywords = [];

    // Perfil de bitrate (gráfico da linha do tempo): curva + seleção por arrasto.
    // A leitura é assíncrona e cancelável — trocar de episódio no meio cancela a leitura anterior.
    private BitrateProfile? _bitrateProfile;
    private CancellationTokenSource? _bitrateCts;
    private (double Start, double End)? _bitrateSelection;
    private bool _bitrateDragging;
    private double _bitrateDragAnchor;
    // geometria corrente do gráfico (recalculada a cada render) — os handlers de ponteiro usam
    private double _plotLeft, _plotWidth, _plotTop, _plotHeight, _plotMaxKbps;
    private XamlRectangle? _bitrateSelRect;
    private XamlLine? _bitrateHoverLine;
    private const double BitrateMinSelectionSeconds = 2.0;
    // janela VISÍVEL da linha do tempo (zoom/pan): [viewStart, viewStart+viewSpan] em tempo
    // virtual. Roda do mouse muda o span (ancorado no cursor); a barra de rolagem muda o
    // início. Span mínimo de 20s é o que dá precisão de segundo p/ capítulos pequenos.
    private double _viewStart;
    private double _viewSpan;
    private bool _barDragging;
    private bool _barThumbPainted;
    private double _barDragStartX, _barDragStartView;
    private const double BitrateMinViewSeconds = 20.0;

    public EpisodesPage()
    {
        InitializeComponent();
        Localize();
        _ = LoadDefaultFolderAsync();
    }

    private void Localize()
    {
        var t = AppServices.Localizer;
        TitleText.Text = t.T("episodes.title");
        BtnPickFolder.Content = t.T("episodes.pickFolder");
        ChaptersHeader.Text = t.T("episodes.chapters");
        BtnAddChapter.Content = t.T("episodes.addChapter");
        BtnDivideByColor.Content = t.T("episodes.divideByColor");
        BtnChaptersMenu.Content = t.T("episodes.moreMenu");
        MenuResetChapters.Text = t.T("episodes.resetChapters");
        BtnEnqueue.Content = t.T("episodes.enqueue");
        CmbUpscaleNone.Content = t.T("episodes.upscaleNone");
        CmbUpscaleOnly.Content = t.T("episodes.upscaleOnly");
        CmbUpscaleBoth.Content = t.T("episodes.upscaleBoth");
        CmbUpscaleMode.Header = t.T("episodes.upscaleMode");
        CmbUpscaleResolution.Header = t.T("episodes.resolution");
        CmbUpscaleModel.Header = t.T("episodes.model");
        CmbModelCugan.Content = t.T("episodes.modelCugan");
        CmbModelEsrgan.Content = t.T("episodes.modelEsrgan");
        CmbModelOnnx.Content = t.T("episodes.modelOnnx");
        BitrateTitle.Text = t.T("episodes.bitrate.title");
        BtnCreateTempChapter.Content = t.T("episodes.bitrate.createTemp");
        CmbVideoCodec.Header = t.T("episodes.codec");
        CmbVideoCodec.ItemsSource = VideoCodecOptions.Options.Select(o => o.Label).ToList();
        CmbVideoCodec.SelectedIndex = 1; // AV1 10bits SVT (qualidade de referência; NVENC fica a escolha manual)
        UpdateSizeEstimateLabels(0);
    }

    /// <summary>Pasta da última sessão (setting "episodes.lastFolder") vence; sem ela, a
    /// Pasta Origem Vídeos (Configurações). Nenhuma das duas = tela começa vazia.</summary>
    private async Task LoadDefaultFolderAsync()
    {
        var last = await AppServices.Settings.GetAsync(SettingsRepository.EpisodesLastFolder);
        if (!string.IsNullOrEmpty(last) && Directory.Exists(last))
        {
            await LoadFolderAsync(last);
            return;
        }

        var source = await AppServices.GetSourceDirectoryAsync();
        if (!string.IsNullOrEmpty(source) && Directory.Exists(source))
            await LoadFolderAsync(source);
    }

    private async void BtnPickFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");

        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
            await LoadFolderAsync(folder.Path);
    }

    private async Task LoadFolderAsync(string folder)
    {
        FolderLabel.Text = folder;
        _episodes.Clear();
        SetDetailVisible(false);
        UpdateResetButton();
        UpdateChapterButtons(); // sem episódio, os botões da row dos capítulos saem

        var files = Directory.EnumerateFiles(folder)
            .Where(f =>
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                return ext is ".mkv" or ".mp4";
            })
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var f in files)
            _episodes.Add(new EpisodeViewModel(f));

        EpisodesList.ItemsSource = _episodes;
        ShowStatus(_episodes.Count == 0
            ? InfoBarSeverity.Warning
            : InfoBarSeverity.Success,
            AppServices.Localizer.T("episodes.found", _episodes.Count),
            _episodes.Count == 0 ? AppServices.Localizer.T("episodes.foundEmptyHint") : null);

        // memoriza a pasta p/ recarregar na próxima vez que abrir a aba (best-effort:
        // falha de banco não pode impedir a navegação de pastas)
        try
        {
            await AppServices.Settings.SetAsync(SettingsRepository.EpisodesLastFolder, folder);
        }
        catch { }

        await Task.CompletedTask;
    }

    /// <summary>Capítulos e estimativas só existem com um vídeo selecionado.</summary>
    private void SetDetailVisible(bool visible)
    {
        DetailPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void EpisodesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EpisodesList.SelectedItem is not EpisodeViewModel ep)
        {
            SetDetailVisible(false);
            return;
        }

        _selected = ep;
        SetDetailVisible(true);
        MatchLabel.Text = "";
        EpisodeInfoLabel.Text = "";
        // o botão de reset aparece logo (o arquivo de edição independe da sonda)
        ep.HasChapterEdits = AppServices.ChapterEdits.ExistsFor(ep.FullPath);
        UpdateResetButton();
        UpdateChapterButtons();
        BindChapters(ep);
        _ = EvaluatePartFilesAsync(ep);

        if (AppServices.Probe is null)
        {
            ShowStatus(InfoBarSeverity.Error,
                AppServices.Localizer.T("episodes.ffprobeMissingTitle"),
                AppServices.Localizer.T("episodes.ffprobeMissingMsg"));
            return;
        }

        // Probe + leitura de keywords/série tocam banco e processo — falha vira InfoBar, não crash
        Ui.Safe(async () => await ProbeEpisodeAsync(ep),
            ex => ShowStatus(InfoBarSeverity.Error, ep.FileName, ex.Message));
    }

    /// <summary>Liga a coleção de capítulos do episódio à lista, com renumeração ao mover/adicionar/remover.</summary>
    private void BindChapters(EpisodeViewModel ep)
    {
        if (_chaptersChangedHandler is not null && ChaptersList.ItemsSource is ObservableCollection<ChapterItemViewModel> oldCol)
            oldCol.CollectionChanged -= _chaptersChangedHandler;

        _chaptersChangedHandler = (_, _) =>
        {
            ResequenceChapters();
            _ = UpdateSizeEstimateAsync();
            _ = EvaluatePartFilesAsync(ep); // reordenar renumera → os NOMES das partes mudam
        };

        ChaptersList.ItemsSource = ep.Chapters;
        ep.Chapters.CollectionChanged += _chaptersChangedHandler;
        ResequenceChapters();
        _ = UpdateSizeEstimateAsync();
    }

    // ---------- grade de capítulos ----------

    /// <summary>Botões da row dos Capítulos só existem com episódio selecionado.</summary>
    private void UpdateChapterButtons()
    {
        var vis = _selected is not null ? Visibility.Visible : Visibility.Collapsed;
        BtnDivideByColor.Visibility = vis;
        BtnAddChapter.Visibility = vis;
        BtnChaptersMenu.Visibility = vis;
    }

    /// <summary>Sufixo " - S01E02" para o cabeçalho dos detalhes; vazio sem tag no arquivo.</summary>
    private static string TagSuffix(string tag) =>
        tag.Length > 0 ? $" - {tag}" : "";

    private IEnumerable<ChapterItemViewModel> Chapters() =>
        ChaptersList.ItemsSource as IEnumerable<ChapterItemViewModel> ?? [];

    private void ResequenceChapters()
    {
        var i = 1;
        foreach (var chapter in Chapters())
            chapter.Number = i++;
    }

    private async Task ProbeEpisodeAsync(EpisodeViewModel ep)
    {
        EpisodeInfo info;
        try
        {
            info = ep.Probed ?? await AppServices.Probe!.ProbeAsync(ep.FullPath);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, $"{AppServices.Localizer.T("episodes.ffprobeMissingTitle")}: {ep.FileName}", ex.Message);
            return;
        }

        ep.Probed = info;
        ep.Ordered = await ResolveOrderedAsync(ep);
        var keywords = await AppServices.Keywords.GetAllAsync();
        _keywords = keywords;
        var series = await AppServices.Series.FindByEpisodeAsync(ep.FileName);
        ep.Series = series;

        // Nome da série + tag do episódio (SXXEXX extraído do nome do arquivo)
        var tag = System.Text.RegularExpressions.Regex.Match(ep.FileName, @"[sS]\d+[eE]\d+").Value;
        MatchLabel.Text = series is not null
            ? series.Name + TagSuffix(tag)
            : AppServices.Localizer.T("episodes.seriesUnregistered") + TagSuffix(tag);

        EpisodeInfoLabel.Text =
            $"{info.AudioStreams.Count} trilha(s) de áudio · {info.SubtitleStreams.Count} legenda(s) · " +
            $"{info.Chapters.Count} capítulos · {TimeSpan.FromSeconds(info.DurationSeconds):hh\\:mm\\:ss}";

        // Grade de capítulos: arquivo de edição salvo vence; sem edição, constrói da
        // sonda na primeira vez (edições em memória são preservadas)
        if (ep.Chapters.Count == 0)
            await LoadChapterGridAsync(ep, series, info, keywords);

        // Arquivo sem capítulos ganhou o default (00:00:00.000 → duração): o rótulo
        // mostra o capítulo efetivo da lista, não o do source
        EpisodeInfoLabel.Text =
            $"{info.AudioStreams.Count} trilha(s) de áudio · {info.SubtitleStreams.Count} legenda(s) · " +
            $"{ep.Chapters.Count} capítulo(s) · {TimeSpan.FromSeconds(info.DurationSeconds):hh\\:mm\\:ss}";

        UpdateResetButton();
        await UpdateSizeEstimateAsync();
        await RefreshTargetLabelsAsync(); // rótulo com kbps/CQ REAL do codec (não só a classe)
        StatusInfo.IsOpen = false;

        // curva de bitrate: depende da grade (ordenados compõem da linha do tempo virtual)
        _ = LoadBitrateProfileAsync(ep);
    }

    /// <summary>Origem da grade: grade editada salva (chapters-edits) VENCE os capítulos do
    /// vídeo — tempos, títulos, classes, marcação e bitrates por capítulo vêm do arquivo;
    /// sem edição salva, constrói da sonda com a classificação/bitrates da série.</summary>
    /// <summary>Resolve os links de capítulos ordenados do episódio (null = arquivo comum).
    /// Falha de resolução (arquivo linkado fora da pasta) vira InfoBar e a grade cai na
    /// guarda de capítulo único — nunca na grade "torta" de capítulos achatados em 0.</summary>
    private async Task<OrderedResolution?> ResolveOrderedAsync(EpisodeViewModel ep)
    {
        var t = AppServices.Localizer;
        if (AppServices.OrderedChapters is null ||
            !string.Equals(Path.GetExtension(ep.FullPath), ".mkv", StringComparison.OrdinalIgnoreCase) ||
            ep.Probed is not { Chapters.Count: >= 2 })
            return null;

        try
        {
            var resolved = await AppServices.OrderedChapters.ResolveAsync(ep.FullPath);
            if (resolved is { Failed: true } fail)
                ShowStatus(InfoBarSeverity.Warning, ep.FileName,
                    t.T("episodes.orderedMissing", fail.MissingChapter ?? ""));
            else if (resolved is not null)
                ShowStatus(InfoBarSeverity.Informational, ep.FileName, t.T("episodes.orderedResolved",
                    resolved.Parts.Count(p => p.SourcePath is not null)));
            return resolved;
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, ep.FileName, ex.Message);
            return null;
        }
    }

    private async Task LoadChapterGridAsync(
        EpisodeViewModel ep, Series? series, EpisodeInfo info, IReadOnlyList<KeywordRule> keywords)
    {
        var saved = AppServices.ChapterEdits.Load(ep.FullPath);
        if (saved is { Count: > 0 })
        {
            foreach (var r in saved)
                ep.Chapters.Add(CreateChapterVM(r, series));
            ReattachOrderedCuts(ep);
            ep.HasChapterEdits = true;
            return;
        }

        // Capítulos ordenados resolvidos: a grade vem do PLANO linkado e opera na linha do
        // tempo VIRTUAL do arquivo final (Opening 0:00 → 1:28.272, Episódio 1:28.272 → …) —
        // os cortes dentro de cada arquivo ficam nos campos Cut* da linha.
        if (TryRebuildOrderedGrade(ep, keywords))
        {
            ep.HasChapterEdits = false;
            return;
        }

        var ranges = AppServices.Chapters.BuildRanges(info.Chapters, info.DurationSeconds);
        foreach (var r in ranges)
            ep.Chapters.Add(CreateChapterVM(r.Number, r.Title, r.StartSeconds, r.EndSeconds, series, keywords));
        ep.HasChapterEdits = false;
        await Task.CompletedTask;
    }

    /// <summary>Reconstrói a grade do PLANO ordenado (linha do tempo virtual do arquivo
    /// final, cortes nos campos Cut*). false = o episódio não tem plano resolvido.</summary>
    private bool TryRebuildOrderedGrade(EpisodeViewModel ep, IReadOnlyList<KeywordRule> keywords)
    {
        if (ep.Ordered is not { Failed: false } ord)
            return false;

        var virtualStart = 0.0;
        var n = 1;
        foreach (var p in ord.Parts)
        {
            var virtualEnd = virtualStart + p.DurationSeconds;
            var cls = ChapterService.Classify(p.Title, keywords);
            ep.Chapters.Add(CreateOrderedChapterVM(n++, p, virtualStart, virtualEnd, cls, KbpsFor(cls, ep.Series)));
            virtualStart = virtualEnd;
        }
        return true;
    }

    /// <summary>JSONs de grade salvos sem os cortes por arquivo (grades comuns, ou a janela
    /// curta do primeiro build 0.66, que só gravava cortes das linhas com SourcePath) caem no
    /// fallback "corte = tempo virtual" — ERRADO nas linhas do próprio episódio de uma grade
    /// ordenada (offset ≠ 0: gerava -ss 88.271/-ss 1443.417 num arquivo de 1296,5s). Reanexa
    /// o corte do PLANO pelas chaves (Título, SourcePath), mantendo o offset invariante: o
    /// tempo virtual da linha (editável) vence, o corte o acompanha na mesma medida.</summary>
    private void ReattachOrderedCuts(EpisodeViewModel ep)
    {
        if (ep.Ordered is not { Failed: false } ord)
            return;

        var planStart = 0.0;
        foreach (var p in ord.Parts)
        {
            var planVirtualStart = planStart;
            planStart += p.DurationSeconds;
            var planOffset = planVirtualStart - p.StartSeconds;

            foreach (var c in ep.Chapters)
            {
                // linha já tem corte próprio persistido (≠ virtual) → não mexe
                if (c.Title != p.Title || c.SourcePath != p.SourcePath ||
                    c.CutStartSeconds != c.StartSeconds || c.CutEndSeconds != c.EndSeconds)
                    continue;

                c.CutStartSeconds = c.StartSeconds - planOffset;
                c.CutEndSeconds = c.CutStartSeconds + (c.EndSeconds - c.StartSeconds);
            }
        }
    }

    /// <summary>Nomes das partes que a grade PÓS-RESET vai usar (ordenada quando resolvida;
    /// BuildRanges da sonda no caso comum) — define o que é órfão no disco.</summary>
    private IEnumerable<string> GradeNamesAfterReset(EpisodeViewModel ep, EpisodeInfo info, string baseName)
    {
        if (ep.Ordered is { Failed: false } ord)
            return ord.Parts.Select((p, i) => JobPaths.PartFileName(i + 1, p.Title, baseName));
        return AppServices.Chapters.BuildRanges(info.Chapters, info.DurationSeconds)
            .Select(r => JobPaths.PartFileName(r.Number, r.Title, baseName));
    }

    /// <summary>Linha da grade para uma parte de capítulo ordenado. StartSeconds/EndSeconds
    /// são os tempos VIRTUAIS no arquivo final; CutStart/CutEnd guardam o corte dentro do
    /// arquivo de origem (SourcePath).</summary>
    private ChapterItemViewModel CreateOrderedChapterVM(
        int number, OrderedPart p, double virtualStart, double virtualEnd, BitrateClass cls, int kbps)
    {
        var chapter = new ChapterItemViewModel
        {
            Number = number,
            Title = p.Title,
            TimeRange = $"{FormatTime(virtualStart)} → {FormatTime(virtualEnd)}",
            Class = cls,
            TargetKbps = kbps,
            TargetLabel = ClassLabel(cls),
            StartSeconds = virtualStart,
            EndSeconds = virtualEnd,
            SourcePath = p.SourcePath,
            CutStartSeconds = p.StartSeconds,
            CutEndSeconds = p.EndSeconds,
        };
        HookChapter(chapter);
        return chapter;
    }

    private ChapterItemViewModel CreateChapterVM(ChapterEditRecord r, Series? series)
    {
        var cls = ChapterEditsStore.ParseClass(r.Class);
        var kbps = r.TargetKbps > 0 ? r.TargetKbps : KbpsFor(cls, series);
        var chapter = new ChapterItemViewModel
        {
            Number = r.Number,
            Title = r.Title,
            TimeRange = $"{FormatTime(r.StartSeconds)} → {FormatTime(r.EndSeconds)}",
            Class = cls,
            TargetKbps = kbps,
            TargetLabel = ClassLabel(cls),
            StartSeconds = r.StartSeconds,
            EndSeconds = r.EndSeconds,
            Include = r.Include,
            IsTemporary = r.IsTemporary,
            Preset = r.Preset,
            Cq = r.Cq,
            SourcePath = r.SourcePath,
            CutStartSeconds = r.CutStartSeconds ?? r.StartSeconds,
            CutEndSeconds = r.CutEndSeconds ?? r.EndSeconds,
        };
        HookChapter(chapter);
        return chapter;
    }

    /// <summary>"Resetar Capítulos" vive no menu "Mais ..." e só fica habilitado com grade editada salva.</summary>
    private void UpdateResetButton() =>
        MenuResetChapters.IsEnabled = _selected?.HasChapterEdits == true;

    /// <summary>Grava a grade atual como edição do episódio (chamado ao adicionar/editar/
    /// remover capítulo). Grade vazia apaga a edição — volta ao comportamento original.</summary>
    private void SaveChapterEdits(EpisodeViewModel? ep)
    {
        if (ep is null)
            return;

        try
        {
            if (ep.Chapters.Count == 0)
            {
                AppServices.ChapterEdits.Delete(ep.FullPath);
                ep.HasChapterEdits = false;
            }
            else
            {
                // cortes de TODAS as linhas: nas grades ordenadas as linhas do PRÓPRIO
                // episódio têm offset ≠ 0 (corte ≠ tempo virtual) — gravar null nelas
                // fazia o reload cair em "corte = virtual" e gerar -ss além do fim do arquivo
                AppServices.ChapterEdits.Save(ep.FullPath, [.. ep.Chapters.Select(c =>
                    new ChapterEditRecord(c.Number, c.Title, c.StartSeconds, c.EndSeconds,
                        ChapterEditsStore.FormatClass(c.Class), c.TargetKbps, c.Include, c.IsTemporary,
                        c.Preset, c.Cq, c.SourcePath, c.CutStartSeconds, c.CutEndSeconds))]);
                ep.HasChapterEdits = true;
            }
            UpdateResetButton();
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, ep.FileName, ex.Message);
        }
    }

    private async void BtnResetChapters_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } ep)
            return;

        // partes no disco que deixam de corresponder a capítulos após o reset → apagar.
        // Computado ANTES de mexer em qualquer coisa (a grade pós-reset vem da sonda)
        var baseName = Path.GetFileNameWithoutExtension(ep.FullPath);
        var workDir = JobPaths.WorkDirectory(AppServices.GetOutputDirectory(), baseName);
        var orphans = new List<string>();
        if (ep.Probed is { } infoPre)
        {
            var current = Chapters().Select(c =>
                JobPaths.PartFileName(c.Number, c.Title, baseName)).ToHashSet(StringComparer.Ordinal);
            var after = GradeNamesAfterReset(ep, infoPre, baseName);
            orphans = [.. current.Except(after)
                .Select(f => Path.Combine(workDir, f))
                .Where(File.Exists)];
        }

        if (orphans.Count > 0)
        {
            var t = AppServices.Localizer;
            var dialog = new ContentDialog
            {
                Title = t.T("episodes.resetChapters"),
                Content = t.T("episodes.resetWithFilesMsg", orphans.Count),
                PrimaryButtonText = t.T("episodes.partRemoveYes"),
                CloseButtonText = t.T("episodes.addDialog.cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
        }

        try
        {
            AppServices.ChapterEdits.Delete(ep.FullPath);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, ep.FileName, ex.Message);
            return;
        }

        ep.HasChapterEdits = false;
        UpdateResetButton();

        // reconstrói a grade a partir do vídeo (probe em cache) com bitrates da série —
        // exatamente o estado de quem nunca editou este episódio
        if (ep.Probed is not { } info)
            return;

        Ui.Safe(async () =>
        {
            var keywords = await AppServices.Keywords.GetAllAsync();
            ep.Chapters.Clear();
            if (!TryRebuildOrderedGrade(ep, keywords))
            {
                var ranges = AppServices.Chapters.BuildRanges(info.Chapters, info.DurationSeconds);
                foreach (var r in ranges)
                    ep.Chapters.Add(CreateChapterVM(r.Number, r.Title, r.StartSeconds, r.EndSeconds, ep.Series, keywords));
            }
            ResequenceChapters();
            await RefreshTargetLabelsAsync();
            UpdateChapterKbpsLabels();

            // os itens da grade editada que sumiram levam seus arquivos junto
            foreach (var f in orphans)
            {
                try
                {
                    File.Delete(f);
                    PartProbeCache.TryRemove(f.ToUpperInvariant(), out _);
                }
                catch (Exception ex)
                {
                    ShowStatus(InfoBarSeverity.Error, f, ex.Message);
                }
            }
            await UpdateSizeEstimateAsync();
        }, ex => ShowStatus(InfoBarSeverity.Error, ep.FileName, ex.Message));
    }

    private ChapterItemViewModel CreateChapterVM(int number, string title, double start, double end, Series? series, IReadOnlyList<KeywordRule> keywords)
    {
        var cls = ChapterService.Classify(title, keywords);
        var kbps = KbpsFor(cls, series);
        var chapter = new ChapterItemViewModel
        {
            Number = number,
            Title = title,
            TimeRange = $"{FormatTime(start)} → {FormatTime(end)}",
            Class = cls,
            TargetKbps = kbps,
            TargetLabel = ClassLabel(cls),
            StartSeconds = start,
            EndSeconds = end,
        };
        HookChapter(chapter);
        return chapter;
    }

    /// <summary>Marcas/desmarcas de "incluir" recalculam a estimativa de tamanho. Aproveita
    /// a criação para normalizar os tempos de corte: grades sem capítulo ordenado não setam
    /// CutStart/CutEnd (== 0/0) e ficam com corte = tempo virtual.</summary>
    private void HookChapter(ChapterItemViewModel chapter)
    {
        if (chapter.CutStartSeconds == 0 && chapter.CutEndSeconds == 0)
        {
            chapter.CutStartSeconds = chapter.StartSeconds;
            chapter.CutEndSeconds = chapter.EndSeconds;
        }
        chapter.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChapterItemViewModel.Include) or nameof(ChapterItemViewModel.TargetLabel))
                _ = UpdateSizeEstimateAsync();
        };
    }

    private static int KbpsFor(BitrateClass cls, Series? series) => cls switch
    {
        BitrateClass.Opening => series?.OpeningKbps ?? DefaultOpeningKbps,
        BitrateClass.Ending => series?.EndingKbps ?? DefaultEndingKbps,
        // Cena crítica usa o maior bitrate disponível da série (abertura), sem virar capítulo no arquivo final
        BitrateClass.Critical => series?.OpeningKbps ?? DefaultOpeningKbps,
        _ => series?.EpisodeKbps ?? DefaultEpisodeKbps,
    };

    private string ClassLabel(BitrateClass cls) => cls switch
    {
        BitrateClass.Opening => AppServices.Localizer.T("class.opening"),
        BitrateClass.Ending => AppServices.Localizer.T("class.ending"),
        BitrateClass.Critical => AppServices.Localizer.T("class.critical"),
        _ => AppServices.Localizer.T("class.episode"),
    };

    /// <summary>Codec selecionado na barra de configurações (com cache da config da aba Encodes).</summary>
    private async Task<CodecEncodeConfig> GetSelectedCodecConfigAsync()
    {
        var code = VideoCodecOptions.Options[
            Math.Clamp(CmbVideoCodec.SelectedIndex, 0, VideoCodecOptions.Options.Length - 1)].Code;
        if (_codecCfgFor != code)
        {
            _codecCfg = await AppServices.EncodeConfigs.GetAsync(code);
            _codecCfgFor = code;
        }

        return _codecCfg!;
    }

    private async void CmbVideoCodec_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Trocou o codec: rótulos dos capítulos (CQ esconde kbps) e estimativas mudam
        if (_selected?.Probed is null)
            return;

        await RefreshTargetLabelsAsync();
        await UpdateSizeEstimateAsync();
    }

    /// <summary>Reconstrói o rótulo da coluna de alvo de TODA a grade com a config corrente
    /// do codec: kbps médio no modo taxa de bits ("Normal · 1000 kbps") ou CQ no modo
    /// qualidade. Roda na criação da grade, ao trocar de codec e depois de editar — o valor
    /// fica sempre visível e atualizado (pedido do dono).</summary>
    private async Task RefreshTargetLabelsAsync()
    {
        var cfg = await GetSelectedCodecConfigAsync();
        foreach (var c in Chapters())
            c.TargetLabel = BuildTargetLabel(c.Class, c.TargetKbps, c.Cq, cfg);
    }

    /// <summary>Rótulo do alvo do capítulo: em CQ mostra o CQ (o do capítulo quando tem
    /// override); em bitrate médio mostra os kbps da parte.</summary>
    private string BuildTargetLabel(BitrateClass cls, int kbps, int cq, CodecEncodeConfig cfg) =>
        cfg.UseConstantQuality
            ? cq > 0 ? $"{ClassLabel(cls)} · CQ {cq}" : ClassLabel(cls)
            : $"{ClassLabel(cls)} · {kbps} kbps";

    private void UpscaleMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Dispara durante o parse do XAML (SelectedIndex no markup), quando os outros
        // combos ainda não existem — guarda de null obrigatória.
        if (CmbUpscaleResolution is null || CmbUpscaleModel is null)
            return;

        var hasUpscale = CmbUpscaleMode.SelectedIndex > 0;
        CmbUpscaleResolution.IsEnabled = hasUpscale;
        // O modelo só aparece com upscale escolhido (e vai por último na row, depois do codec)
        CmbUpscaleModel.Visibility = hasUpscale ? Visibility.Visible : Visibility.Collapsed;
    }

    private (UpscaleMode Mode, string Model, int TargetHeight, string Codec) UpscaleSelection() => new(
        CmbUpscaleMode.SelectedIndex switch
        {
            1 => UpscaleMode.Only,
            2 => UpscaleMode.WithEncode,
            _ => UpscaleMode.None,
        },
        Ui.ModelFromIndex(CmbUpscaleModel.SelectedIndex),
        Ui.HeightFromResolutionIndex(CmbUpscaleResolution.SelectedIndex),
        VideoCodecOptions.Options[Math.Clamp(CmbVideoCodec.SelectedIndex, 0, VideoCodecOptions.Options.Length - 1)].Code);

    /// <summary>Série sem cadastro é cadastrada na hora, com os defaults usados na fila.</summary>
    private async Task<Series> EnsureSeriesAsync(EpisodeViewModel ep)
    {
        if (ep.Series is not null)
            return ep.Series;

        var series = new Series
        {
            Name = ChapterService.StripEpisodeSuffix(ep.FileName),
            EpisodeKbps = DefaultEpisodeKbps,
            OpeningKbps = DefaultOpeningKbps,
            EndingKbps = DefaultEndingKbps,
        };
        series = await AppServices.Series.UpsertAsync(series);
        ep.Series = series;
        return series;
    }

    /// <summary>Keywords do episódio selecionado; sem sonda ainda, usa as padrão — a
    /// classificação ao digitar nos modais não pode depender de ter probeado o vídeo.</summary>
    private IReadOnlyList<KeywordRule> KeywordsForClassify() =>
        _keywords.Count > 0 ? _keywords : ChapterService.DefaultKeywords();

    /// <summary>O kbps ajustado num capítulo vira o padrão da série (write-back): a taxa
    /// calibrada neste episódio é o ponto de partida da próxima encode. Temporários e cena
    /// crítica nunca escrevem; só grava quando o valor difere do cadastrado.</summary>
    private async Task ApplySeriesKbpsWriteBackAsync(ChapterItemViewModel chapter)
    {
        var series = _selected?.Series;
        if (series is null)
            return;
        if (SeriesKbpsSync.Compute(chapter.Class, chapter.TargetKbps, series, chapter.IsTemporary) is not { } change)
            return;

        var t = AppServices.Localizer;
        var (label, oldValue) = chapter.Class switch
        {
            BitrateClass.Opening => (t.T("class.opening"), series.OpeningKbps),
            BitrateClass.Ending => (t.T("class.ending"), series.EndingKbps),
            _ => (t.T("class.episode"), series.EpisodeKbps),
        };
        if (!await AppServices.Series.UpdateKbpsAsync(series.Id, change.EpisodeKbps, change.OpeningKbps, change.EndingKbps))
            return;
        if (change.EpisodeKbps is { } e) series.EpisodeKbps = e;
        if (change.OpeningKbps is { } o) series.OpeningKbps = o;
        if (change.EndingKbps is { } n) series.EndingKbps = n;

        ShowStatus(InfoBarSeverity.Success, t.T("episodes.seriesKbpsUpdated.title"),
            t.T("episodes.seriesKbpsUpdated.msg", label, oldValue, chapter.TargetKbps));
    }

    // ---------- edição de capítulos ----------

    /// <summary>De qual grade o item faz parte — os ✎/✕ da lista apontam para os mesmos handlers.</summary>
    private ObservableCollection<ChapterItemViewModel>? FindOwningCollection(ChapterItemViewModel item)
    {
        if (ChaptersList.ItemsSource is ObservableCollection<ChapterItemViewModel> a && a.Contains(item))
            return a;
        return null;
    }

    private async void RemoveChapter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ChapterItemViewModel item } || _selected is null)
            return;
        var col = FindOwningCollection(item);
        if (col is null)
            return;

        // capítulo com parte já encodeada no disco → excluir o arquivo junto (com
        // confirmação); os capítulos seguintes descem 1 número e suas partes renomeiam
        var baseName = Path.GetFileNameWithoutExtension(_selected.FullPath);
        var path = JobPaths.PartPath(AppServices.GetOutputDirectory(), baseName, item.Number, item.Title);
        var hadFile = File.Exists(path);
        if (hadFile)
        {
            var t = AppServices.Localizer;
            var dialog = new ContentDialog
            {
                Title = t.T("episodes.chapterRemoveTitle"),
                Content = t.T("episodes.chapterRemoveMsg", path),
                PrimaryButtonText = t.T("episodes.partRemoveYes"),
                CloseButtonText = t.T("episodes.addDialog.cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
        }

        var before = SnapshotChapters(col);
        col.Remove(item);
        // a remoção também persiste: sem isso o capítulo removido ressuscitaria
        // ao reabrir o episódio (a grade salva vence os capítulos do vídeo)
        RecomputeChapterEnds(_selected, [.. col]);
        SaveChapterEdits(_selected);

        if (hadFile)
        {
            try
            {
                File.Delete(path);
                PartProbeCache.TryRemove(path.ToUpperInvariant(), out _);
            }
            catch (Exception ex)
            {
                ShowStatus(InfoBarSeverity.Error, path, ex.Message);
            }
        }
        await SyncPartFileNamesAsync(_selected, before);
    }

    /// <summary>Duração de referência da grade: em episódios com capítulos ordenados é o
    /// total VIRTUAL (soma das partes — a grade mostra o arquivo final, que dura mais que
    /// o segmento físico); nos comuns, a da sonda; sem sonda, o maior fim já conhecido.</summary>
    private double EffectiveDuration(EpisodeViewModel ep)
    {
        if (ep.Ordered is { Failed: false } ord)
            return ord.Parts.Sum(p => p.DurationSeconds);
        if (ep.Probed is { } info && info.DurationSeconds > 0)
            return info.DurationSeconds;
        return Chapters().LastOrDefault()?.EndSeconds ?? 0;
    }

    /// <summary>Recalcula o FIM de todos os capítulos da grade: o usuário só informa o início —
    /// o final é o início do próximo (na linha do tempo) e o do último é a duração do vídeo.</summary>
    private void RecomputeChapterEnds(EpisodeViewModel? ep) =>
        RecomputeChapterEnds(ep, Chapters().ToList());

    private void RecomputeChapterEnds(EpisodeViewModel? ep, IReadOnlyList<ChapterItemViewModel> chapters)
    {
        if (ep is null || chapters.Count == 0)
            return;

        var duration = EffectiveDuration(ep);
        var ends = ChapterTimeline.DeriveEnds([.. chapters.Select(c => c.StartSeconds)], duration);
        for (var i = 0; i < chapters.Count; i++)
        {
            var c = chapters[i];
            // offset virtual→corte é INVARIANTE por linha (capítulos ordenados: mover a
            // divisa no tempo virtual desloca o corte do lado de cada arquivo na mesma
            // medida; grade comum: offset 0 e corte == tempo virtual)
            var offset = c.StartSeconds - c.CutStartSeconds;
            c.EndSeconds = ends[i];
            c.CutStartSeconds = c.StartSeconds - offset;
            c.CutEndSeconds = c.CutStartSeconds + (ends[i] - c.StartSeconds);
            c.TimeRange = $"{FormatTime(c.StartSeconds)} → {FormatTime(ends[i])}";
        }

        // os tempos mudaram → o status ✓/✗ das partes no disco pode ter mudado
        _ = EvaluatePartFilesAsync(ep);
        // a estimativa de tamanho corre no CollectionChanged (fins ainda velhos) —
        // recomputa DEPOIS dos fins derivados; sem isso ela nasce errada na inserção
        _ = UpdateSizeEstimateAsync();
        // e o rótulo de média de bitrate ao lado do nome acompanha o novo vão
        UpdateChapterKbpsLabels();
        // as divisas desenhadas no gráfico de bitrate também
        if (_bitrateProfile is not null)
            RenderBitrateProfile();
    }

    // ---- Perfil de bitrate (gráfico da linha do tempo) ----

    /// <summary>Lê os pacotes do episódio e monta a curva. Assíncrono e cancelável:
    /// trocar de episódio no meio cancela a leitura anterior. Falha vira texto no painel,
    /// nunca crash (a grade de capítulos segue usável sem o gráfico).</summary>
    private async Task LoadBitrateProfileAsync(EpisodeViewModel ep)
    {
        _bitrateCts?.Cancel();
        _bitrateCts?.Dispose();
        _bitrateCts = new CancellationTokenSource();
        var ct = _bitrateCts.Token;

        _bitrateProfile = null;
        _bitrateSelection = null;
        _bitrateDragging = false;
        BitrateChip.Visibility = Visibility.Collapsed;
        BitrateCanvas.Children.Clear();
        BitrateBands.Children.Clear();
        BitrateBar.Visibility = Visibility.Collapsed;

        if (AppServices.BitrateProfiles is null)
        {
            BitrateExpander.Visibility = Visibility.Collapsed;
            return;
        }
        BitrateExpander.Visibility = Visibility.Visible;
        BitrateSummary.Text = "";
        BitrateStatus.Text = AppServices.Localizer.T("episodes.bitrate.loading");
        BitrateStatus.Visibility = Visibility.Visible;

        try
        {
            var profile = await BuildBitrateProfileAsync(ep, ct);
            if (!ReferenceEquals(_selected, ep))
                return; // trocou de episódio enquanto lia — o novo já disparou a carga dele
            _bitrateProfile = profile;
            // episódio novo = janela inteira de volta (zoom/pan não atravessam a seleção)
            _viewStart = 0;
            _viewSpan = Math.Max(0.001, profile.DurationSeconds);
            SyncScrollBar();
            BitrateStatus.Visibility = Visibility.Collapsed;
            BitrateSummary.Text = AppServices.Localizer.T("episodes.bitrate.summary",
                profile.MinKbps.ToString("0", CultureInfo.InvariantCulture),
                profile.AverageKbps.ToString("0", CultureInfo.InvariantCulture),
                profile.MaxKbps.ToString("0", CultureInfo.InvariantCulture));
            RenderBitrateProfile();
            UpdateChapterKbpsLabels(); // rótulo de média ao lado do nome de cada capítulo
        }
        catch (OperationCanceledException)
        {
            // cancelado pela troca de episódio
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_selected, ep))
            {
                BitrateStatus.Text = AppServices.Localizer.T("episodes.bitrate.error", ex.Message);
                BitrateStatus.Visibility = Visibility.Visible;
            }
        }
    }

    /// <summary>Curva do episódio na linha do tempo VIRTUAL: arquivo comum lê os pacotes
    /// dele mesmo; ordenado soma os pacotes de cada linha da grade (o corte dentro do
    /// arquivo de origem) deslocados pelo offset virtual da linha — o mesmo arquivo
    /// linkado (CLOP/CLED) é lido UMA vez graças ao cache do serviço.</summary>
    private async Task<BitrateProfile> BuildBitrateProfileAsync(EpisodeViewModel ep, CancellationToken ct)
    {
        var duration = EffectiveDuration(ep);
        var svc = AppServices.BitrateProfiles!;
        if (ep.Ordered is { Failed: false } && ep.Chapters.Count > 0)
        {
            var virtualPackets = new List<VideoPacket>();
            // snapshot ANTES do loop: a sonda de cada origem pausa o foreach por segundos
            // (ffprobe) e edição da grade nesse meio-tempo quebrava a enumeração
            // ("Collection was modified", exceção não observada no crash.log)
            foreach (var row in ep.Chapters.ToList())
            {
                var packets = await svc.GetPacketsAsync(row.SourcePath ?? ep.FullPath, ct);
                var offset = row.StartSeconds - row.CutStartSeconds;
                foreach (var p in packets)
                {
                    if (p.PtsSeconds < row.CutStartSeconds || p.PtsSeconds >= row.CutEndSeconds)
                        continue;
                    virtualPackets.Add(new VideoPacket(p.PtsSeconds + offset, p.Bytes));
                }
            }
            return new BitrateProfile(duration, BitrateProfileService.WindowSeconds,
                BitrateProfileService.Aggregate(virtualPackets, duration));
        }

        var own = await svc.GetPacketsAsync(ep.FullPath, ct);
        return new BitrateProfile(duration, BitrateProfileService.WindowSeconds,
            BitrateProfileService.Aggregate(own, duration));
    }

    /// <summary>Prepara a geometria COMUM do gráfico e da barra colorida: canvas limpo, janela
    /// visível (zoom/pan) re-clampada, área do plot e teto do eixo y. False = nada a desenhar
    /// (sem perfil, painel ainda não medido, duração nula) — a barra já vem limpa nesse caso.</summary>
    private bool TryLayoutBitratePlot()
    {
        BitrateCanvas.Children.Clear();
        _bitrateSelRect = null;
        _bitrateHoverLine = null;
        BitrateBands.Children.Clear();
        if (_bitrateProfile is null || _bitrateProfile.Windows.Count == 0 || _selected is null)
            return false;

        var w = BitrateCanvas.ActualWidth;
        var h = BitrateCanvas.ActualHeight;
        if (w < 60 || h < 40)
            return false; // painel ainda não medido — SizeChanged chama de novo

        var duration = EffectiveDuration(_selected);
        if (duration <= 0)
            return false;

        // janela visível (zoom/pan) em tempo virtual — re-clampada por segurança
        _viewSpan = Math.Clamp(_viewSpan, Math.Min(BitrateMinViewSeconds, duration), duration);
        _viewStart = Math.Clamp(_viewStart, 0, Math.Max(0, duration - _viewSpan));

        const double padL = 8, padR = 8, padT = 16, padB = 18;
        _plotLeft = padL;
        _plotWidth = Math.Max(10, w - padL - padR);
        _plotTop = padT;
        _plotHeight = Math.Max(10, h - padT - padB);
        _plotMaxKbps = Math.Max(500, Math.Ceiling(_bitrateProfile.MaxKbps / 500.0) * 500);

        // recorte no canvas: com zoom, shapes mapeiam pra fora da área visível
        BitrateCanvas.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, w, h) };
        return true;
    }

    /// <summary>Desenha a curva no canvas com shapes XAML (sem Win2D/dependência nova):
    /// área preenchida + linha, linha da média, réguas de tempo, divisas de capítulo da
    /// grade (temporários em laranja), rótulo do pico e o trecho selecionado. A barra
    /// colorida embaixo sai na MESMA janela e escala x (é parte do mesmo gráfico).</summary>
    private void RenderBitrateProfile()
    {
        var canvas = BitrateCanvas;
        if (!TryLayoutBitratePlot() || _bitrateProfile is not { } profile)
            return;
        var viewEnd = _viewStart + _viewSpan;

        RenderBitrateBands(profile);

        double X(double time) => _plotLeft + (time - _viewStart) / _viewSpan * _plotWidth;
        double Y(double kbps) => _plotTop + (1.0 - Math.Min(kbps, _plotMaxKbps) / _plotMaxKbps) * _plotHeight;

        var accent = AccentColor();
        var grid = Windows.UI.Color.FromArgb(40, 128, 128, 128);
        var tickColor = Windows.UI.Color.FromArgb(160, 128, 128, 128);
        var baseY = Y(0);

        // réguas de tempo: passo escolhido pra ~12 rótulos na JANELA visível —
        // dar zoom torna o passo mais fino (5s, 10s, 30s…), é o que dá precisão
        // para marcar capítulos pequenos
        var tick = TickStep(_viewSpan);
        var firstTick = Math.Ceiling((_viewStart + 0.01) / tick) * tick;
        for (var time = firstTick; time <= viewEnd; time += tick)
        {
            var x = X(time);
            canvas.Children.Add(ShapeLine(x, _plotTop, x, _plotTop + _plotHeight, grid, 1));
            var label = new TextBlock { Text = FormatClockShort(time), FontSize = 10, Foreground = new SolidColorBrush(tickColor) };
            Canvas.SetLeft(label, x - 18);
            Canvas.SetTop(label, _plotTop + _plotHeight + 2);
            canvas.Children.Add(label);
        }

        // linha da média (tracejada, amarela)
        canvas.Children.Add(ShapeLine(_plotLeft, Y(profile.AverageKbps),
            _plotLeft + _plotWidth, Y(profile.AverageKbps),
            Windows.UI.Color.FromArgb(150, 255, 196, 0), 1, dash: [4, 3]));

        // divisas de capítulo da grade no tempo VIRTUAL (temporários em laranja)
        foreach (var row in Chapters())
        {
            if (row.StartSeconds <= 0.01 || row.StartSeconds < _viewStart || row.StartSeconds > viewEnd)
                continue;
            var color = row.IsTemporary
                ? Windows.UI.Color.FromArgb(210, 255, 140, 0)
                : Windows.UI.Color.FromArgb(130, accent.R, accent.G, accent.B);
            var x = X(row.StartSeconds);
            canvas.Children.Add(ShapeLine(x, _plotTop, x, _plotTop + _plotHeight, color, row.IsTemporary ? 1.4 : 1));
        }

        // PICOS marcados em VERMELHO no topo do gráfico (pedido do dono): cada janela da
        // curva classificada como ALTO pela régua mín|média|pico ganha um traço vermelho —
        // a MESMA classificação da barra colorida, agora visível dentro do gráfico
        var peakRed = Windows.UI.Color.FromArgb(220, 205, 92, 92);
        foreach (var win in profile.Windows)
        {
            if (BitrateProfileService.ClassifyBand(win.Kbps, profile.AverageKbps, profile.MaxKbps) != BitrateBandLevel.High
                || win.End <= _viewStart || win.Start >= viewEnd)
                continue;
            var x1 = Math.Max(X(win.Start), _plotLeft);
            var x2 = Math.Min(X(win.End), _plotLeft + _plotWidth);
            var marca = new XamlRectangle
            {
                Fill = new SolidColorBrush(peakRed),
                Height = 3,
                Width = Math.Max(1, x2 - x1),
            };
            Canvas.SetLeft(marca, x1);
            Canvas.SetTop(marca, _plotTop);
            canvas.Children.Add(marca);
        }

        // curva: centros das janelas VISÍVEIS + pontos nas bordas da janela
        // (com zoom a área cobre o vão inteiro, não para no primeiro/último centro)
        var inView = new List<BitrateWindow>(profile.Windows.Count);
        foreach (var win in profile.Windows)
            if (win.End > _viewStart && win.Start < viewEnd)
                inView.Add(win);
        if (inView.Count == 0)
            return;

        var curve = new List<Windows.Foundation.Point>(inView.Count + 2);
        curve.Add(new Windows.Foundation.Point(X(_viewStart), Y(inView[0].Kbps)));
        foreach (var win in inView)
            curve.Add(new Windows.Foundation.Point(X((win.Start + win.End) / 2), Y(win.Kbps)));
        curve.Add(new Windows.Foundation.Point(X(viewEnd), Y(inView[^1].Kbps)));

        var fill = new PointCollection();
        fill.Add(new Windows.Foundation.Point(X(_viewStart), baseY));
        foreach (var p in curve)
            fill.Add(p);
        fill.Add(new Windows.Foundation.Point(X(viewEnd), baseY));
        canvas.Children.Add(new XamlPolygon
        {
            Points = fill,
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(60, accent.R, accent.G, accent.B)),
        });
        var curvePts = new PointCollection();
        foreach (var p in curve)
            curvePts.Add(p);
        canvas.Children.Add(new XamlPolyline
        {
            Points = curvePts,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = 1.6,
        });

        // rótulo do pico no topo
        var peak = profile.Windows.MaxBy(x => x.Kbps)!;
        var peakLabel = new TextBlock
        {
            Text = AppServices.Localizer.T("episodes.bitrate.peak", peak.Kbps.ToString("0", CultureInfo.InvariantCulture)),
            FontSize = 10,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(200, accent.R, accent.G, accent.B)),
        };
        Canvas.SetLeft(peakLabel, _plotLeft);
        Canvas.SetTop(peakLabel, 0);
        canvas.Children.Add(peakLabel);

        // trecho selecionado persiste entre renders
        if (_bitrateSelection is { } sel)
            _bitrateSelRect = DrawSelectionRect(sel);
    }

    /// <summary>Barra colorida sob o gráfico — parte do MESMO gráfico: mesma janela visível
    /// (zoom/pan) e mesma escala x, coluna a coluna com a curva. Os blocos são alinhados no
    /// tempo (múltiplos do passo a partir de 0: ficam colados na curva quando a janela
    /// desliza) e o passo afina com o zoom (<see cref="BitrateProfileService.BandSecondsFor"/>:
    /// 1 minuto com o episódio inteiro na tela → 5 s, a janela da curva, no zoom máximo).
    /// Cor pela régua mín/média/pico do cabeçalho, que é GLOBAL — um trecho vermelho continua
    /// vermelho ao dar zoom. Chamar depois de <see cref="TryLayoutBitratePlot"/>.</summary>
    private void RenderBitrateBands(BitrateProfile profile)
    {
        var bandsCanvas = BitrateBands;
        if (bandsCanvas.ActualWidth < 60)
            return; // painel ainda não medido — o SizeChanged re-renderiza tudo

        var viewEnd = _viewStart + _viewSpan;
        var step = BitrateProfileService.BandSecondsFor(_viewSpan, _plotWidth);
        // respiro entre blocos, proporcional ao tamanho deles (1px no episódio inteiro)
        var gap = Math.Clamp(step / _viewSpan * _plotWidth * 0.04, 1, 4);
        var avg = profile.AverageKbps;
        var max = profile.MaxKbps;

        foreach (var band in BitrateProfileService.AggregateBands(profile, step))
        {
            if (band.End <= _viewStart || band.Start >= viewEnd)
                continue; // fora da janela visível
            // bloco cortado nas bordas da JANELA (não do bloco): a barra termina onde o
            // gráfico termina e o pedaço que saiu da tela volta inteiro no pan
            var from = Math.Max(band.Start, _viewStart);
            var to = Math.Min(band.End, viewEnd);
            var color = BitrateProfileService.ClassifyBand(band.Kbps, avg, max) switch
            {
                BitrateBandLevel.Low => Windows.UI.Color.FromArgb(230, 46, 139, 87),   // verde (SeaGreen)
                BitrateBandLevel.Mid => Windows.UI.Color.FromArgb(230, 218, 165, 32),  // amarelo (Goldenrod)
                _ => Windows.UI.Color.FromArgb(230, 205, 92, 92),                      // vermelho (IndianRed)
            };
            var block = new XamlRectangle
            {
                Fill = new SolidColorBrush(color),
                Width = Math.Max(1, (to - from) / _viewSpan * _plotWidth - gap),
                Height = 10,
            };
            Canvas.SetLeft(block, _plotLeft + (from - _viewStart) / _viewSpan * _plotWidth);
            Canvas.SetTop(block, 0);
            // tooltip do bloco: intervalo + média de kbps da faixa
            ToolTipService.SetToolTip(block, AppServices.Localizer.T("episodes.bitrate.bandTooltip",
                BandLabel(band.Start), BandLabel(band.End),
                band.Kbps.ToString("0", CultureInfo.InvariantCulture)));
            bandsCanvas.Children.Add(block);
        }
    }

    /// <summary>Instante do bloco como m:ss com floor ("2:00", "2:05" nos blocos finos do
    /// zoom, "24:34" no fim truncado pela duração — nunca estoura para :60).</summary>
    private static string BandLabel(double seconds) =>
        $"{(int)(seconds / 60)}:{(int)seconds % 60:00}";

    private XamlRectangle DrawSelectionRect((double Start, double End) sel)
    {
        var rect = new XamlRectangle
        {
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(50, 255, 140, 0)),
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 255, 140, 0)),
            StrokeThickness = 1,
        };
        Canvas.SetLeft(rect, _plotLeft + (sel.Start - _viewStart) / _viewSpan * _plotWidth);
        Canvas.SetTop(rect, _plotTop);
        rect.Width = Math.Max(2, (sel.End - sel.Start) / _viewSpan * _plotWidth);
        rect.Height = _plotHeight;
        BitrateCanvas.Children.Add(rect);
        return rect;
    }

    private static XamlLine ShapeLine(double x1, double y1, double x2, double y2,
        Windows.UI.Color color, double thickness, double[]? dash = null)
    {
        var line = new XamlLine
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
        };
        if (dash is not null)
        {
            line.StrokeDashArray = new DoubleCollection();
            foreach (var d in dash)
                line.StrokeDashArray.Add(d);
        }
        return line;
    }

    private static Windows.UI.Color AccentColor()
    {
        try
        {
            return (Windows.UI.Color)Application.Current.Resources["SystemAccentColor"];
        }
        catch
        {
            return Microsoft.UI.Colors.SkyBlue;
        }
    }

    private static double TickStep(double spanSeconds)
    {
        foreach (var s in new double[] { 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 })
            if (spanSeconds / s <= 12)
                return s;
        return 3600;
    }

    private static string FormatClockShort(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm") : ts.ToString(@"m\:ss");
    }

    /// <summary>Tempo na posição x da área do plot — escala compartilhada pelo gráfico e pela
    /// barra colorida (mesma janela de zoom, mesmo padding).</summary>
    private double TimeAtX(double x) =>
        Math.Clamp((x - _plotLeft) / Math.Max(1, _plotWidth), 0, 1) * _viewSpan + _viewStart;

    private double TimeAtPointer(PointerRoutedEventArgs e) =>
        TimeAtX(e.GetCurrentPoint(BitrateCanvas).Position.X);

    private void BitrateCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_bitrateProfile is null || _selected is null)
            return;
        var time = TimeAtPointer(e);
        _bitrateDragging = true;
        _bitrateDragAnchor = time;
        _bitrateSelection = (time, time);
        BitrateCanvas.CapturePointer(e.Pointer);
        UpdateSelectionVisual();
        e.Handled = true;
    }

    private void BitrateCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_bitrateProfile is null || _selected is null)
            return;
        var time = TimeAtPointer(e);
        UpdateHover(time, e.GetCurrentPoint(BitrateCanvas).Position);
        if (_bitrateDragging)
        {
            _bitrateSelection = (Math.Min(_bitrateDragAnchor, time), Math.Max(_bitrateDragAnchor, time));
            UpdateSelectionVisual();
        }
        e.Handled = true;
    }

    private void BitrateCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_bitrateDragging)
            return;
        _bitrateDragging = false;
        BitrateCanvas.ReleasePointerCapture(e.Pointer);
        var time = TimeAtPointer(e);
        _bitrateSelection = (Math.Min(_bitrateDragAnchor, time), Math.Max(_bitrateDragAnchor, time));
        ShowSelectionChip();
        e.Handled = true;
    }

    private void BitrateCanvas_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        BitrateHover.Visibility = Visibility.Collapsed;
        if (_bitrateHoverLine is not null)
            _bitrateHoverLine.Visibility = Visibility.Collapsed;
    }

    private void BitrateCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _bitrateDragging = false;

    /// <summary>Re-renderiza quando o gráfico OU a barra colorida mudam de tamanho (mesmo
    /// Grid, mas cada um mede no seu momento — a barra pode chegar depois do primeiro render).</summary>
    private void BitratePlot_SizeChanged(object sender, SizeChangedEventArgs e) =>
        RenderBitrateProfile();

    /// <summary>Zoom pela RODA do mouse, ancorado no ponto sob o cursor: o tempo embaixo
    /// da ponta fica parado — é o que permite fechar no corte exato. O vão mínimo visível
    /// (20 s) dá precisão de segundo para capítulos pequenos. Vale para o gráfico e para a
    /// barra colorida (mesma escala x: a roda sobre ela aproxima o mesmo ponto da curva).</summary>
    private void BitrateZoom_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_bitrateProfile is null || _selected is null)
            return;
        var duration = EffectiveDuration(_selected);
        if (duration <= 0)
            return;
        var point = e.GetCurrentPoint((UIElement)sender);
        var delta = point.Properties.MouseWheelDelta;
        if (delta == 0)
            return;

        var anchor = TimeAtX(point.Position.X);
        var newSpan = Math.Clamp(
            delta > 0 ? _viewSpan / 1.25 : _viewSpan * 1.25,
            Math.Min(BitrateMinViewSeconds, duration), duration);
        var ratio = Math.Clamp((anchor - _viewStart) / Math.Max(0.001, _viewSpan), 0, 1);
        _viewSpan = newSpan;
        _viewStart = Math.Clamp(anchor - ratio * newSpan, 0, Math.Max(0, duration - newSpan));

        SyncScrollBar();
        RenderBitrateProfile();
        e.Handled = true;
    }

    /// <summary>Espelha a janela visível na barra PRÓPRIA: o polegar ocupa a fração
    /// _viewSpan/duration do trilho e o deslocamento esquerdo é o offset da janela.
    /// Some quando a janela cobre o episódio todo (nada saiu da tela).</summary>
    private void SyncScrollBar()
    {
        var duration = Math.Max(0.001, EffectiveDuration(_selected!));
        var maxOffset = Math.Max(0, duration - _viewSpan);
        // barra recem-visivel ainda nao medida (Collapsed nao mede) — usa o canvas
        var trackW = BitrateBar.ActualWidth;
        if (trackW < 20)
            trackW = Math.Max(20, BitrateCanvas.ActualWidth - 16);
        var thumbW = Math.Clamp(trackW * _viewSpan / duration, 24, trackW);
        var left = (trackW - thumbW) * (_viewStart / Math.Max(0.001, maxOffset));
        BitrateBarThumb.Width = thumbW;
        BitrateBarThumb.Margin = new Thickness(left, 0, 0, 0);
        if (_barThumbPainted is false)
        {
            // SystemAccentColorPrimaryBrush não existe nesta app: pinta o polegar via
            // AccentColor() UMA vez (mesma cor da curva, com fallback)
            BitrateBarThumb.Background = new SolidColorBrush(AccentColor());
            _barThumbPainted = true;
        }
        BitrateBar.Visibility = maxOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- arrasto da barra própria (pan da janela) ----

    private void BitrateBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_bitrateProfile is null || _selected is null)
            return;
        var duration = EffectiveDuration(_selected);
        if (duration - _viewSpan <= 0.5)
            return; // janela cobre tudo — nada a navegar
        var x = e.GetCurrentPoint(BitrateBar).Position.X;
        var trackW = Math.Max(1.0, BitrateBar.ActualWidth);
        BitrateBar.CapturePointer(e.Pointer);
        _barDragging = true;
        _barDragStartX = x;
        // clique no trilho: a janela salta DIRETO pro ponto clicado (proporção do trilho)
        var maxOffset = Math.Max(0, duration - _viewSpan);
        _viewStart = Math.Clamp(x / trackW, 0, 1) * maxOffset;
        _barDragStartView = _viewStart;
        SyncScrollBar();
        RenderBitrateProfile();
        e.Handled = true;
    }

    private void BitrateBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_barDragging)
            return;
        var duration = Math.Max(0.001, EffectiveDuration(_selected!));
        var maxOffset = Math.Max(0, duration - _viewSpan);
        var trackW = Math.Max(1.0, BitrateBar.ActualWidth);
        var x = e.GetCurrentPoint(BitrateBar).Position.X;
        _viewStart = Math.Clamp(_barDragStartView + (x - _barDragStartX) / trackW * duration, 0, maxOffset);
        SyncScrollBar();
        RenderBitrateProfile();
        e.Handled = true;
    }

    private void BitrateBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_barDragging)
            return;
        _barDragging = false;
        BitrateBar.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void BitrateBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _barDragging = false;

    /// <summary>kbps no instante dado (janela da curva que contém o tempo).</summary>
    private double KbpsAt(double time)
    {
        if (_bitrateProfile is null || _bitrateProfile.Windows.Count == 0)
            return 0;
        return _bitrateProfile.Windows.FirstOrDefault(x => time >= x.Start && time < x.End)?.Kbps
               ?? _bitrateProfile.Windows[^1].Kbps;
    }

    private void UpdateHover(double time, Windows.Foundation.Point pos)
    {
        BitrateHoverText.Text = $"{FormatTime(time)} · {KbpsAt(time):0} kbps";
        BitrateHover.Visibility = Visibility.Visible;
        var left = pos.X + 14;
        var top = pos.Y + 14;
        if (left + 140 > BitrateCanvas.ActualWidth)
            left = pos.X - 150;
        if (top + 30 > BitrateCanvas.ActualHeight)
            top = pos.Y - 30;
        BitrateHover.Margin = new Thickness(Math.Max(0, left), Math.Max(0, top), 0, 0);

        // linha-guia vertical no ponto do hover
        if (_bitrateHoverLine is null)
        {
            _bitrateHoverLine = ShapeLine(0, _plotTop, 0, _plotTop + _plotHeight,
                Windows.UI.Color.FromArgb(110, 255, 255, 255), 1);
            BitrateCanvas.Children.Add(_bitrateHoverLine);
        }
        _bitrateHoverLine.Visibility = Visibility.Visible;
        var x = _plotLeft + (time - _viewStart) / Math.Max(0.001, _viewSpan) * _plotWidth;
        _bitrateHoverLine.X1 = _bitrateHoverLine.X2 = x;
    }

    private void UpdateSelectionVisual()
    {
        if (_bitrateSelection is not { } sel)
            return;
        if (_bitrateSelRect is null)
        {
            _bitrateSelRect = DrawSelectionRect(sel);
            return;
        }
        Canvas.SetLeft(_bitrateSelRect, _plotLeft + (sel.Start - _viewStart) / _viewSpan * _plotWidth);
        _bitrateSelRect.Width = Math.Max(2, (sel.End - sel.Start) / _viewSpan * _plotWidth);
    }

    private void ShowSelectionChip()
    {
        if (_bitrateSelection is not { } sel || _selected is null)
        {
            BitrateChip.Visibility = Visibility.Collapsed;
            return;
        }
        var duration = EffectiveDuration(_selected);
        sel = (Math.Clamp(sel.Start, 0, duration), Math.Clamp(sel.End, 0, duration));
        if (sel.End - sel.Start < BitrateMinSelectionSeconds)
        {
            // clique simples sem arrasto: nada a marcar
            _bitrateSelection = null;
            BitrateChip.Visibility = Visibility.Collapsed;
            RenderBitrateProfile();
            return;
        }
        // snap nas divisas existentes antes de tudo — o chip e o retângulo mostram
        // os tempos JÁ ajustados, que são os que vão virar capítulo
        sel = SnapToBoundaries(sel, duration);
        if (sel.End - sel.Start < BitrateMinSelectionSeconds)
        {
            // snap colapsou o trecho (as pontas caíram na mesma divisa)
            _bitrateSelection = null;
            BitrateChip.Visibility = Visibility.Collapsed;
            RenderBitrateProfile();
            return;
        }
        _bitrateSelection = sel;
        RenderBitrateProfile(); // retângulo pula pro lugar ajustado (feedback do snap)
        BitrateChipText.Text = AppServices.Localizer.T("episodes.bitrate.chip",
            FormatTime(sel.Start), FormatTime(sel.End),
            SelectionAverageKbps(sel.Start, sel.End).ToString("0", CultureInfo.InvariantCulture));
        BitrateChip.Visibility = Visibility.Visible;
    }

    /// <summary>Média ponderada pelo vão de cada janela dentro da seleção — é o bitrate
    /// sugerido do capítulo temporário (a região de pico pede mais bits que a média).</summary>
    private double SelectionAverageKbps(double start, double end)
    {
        if (_bitrateProfile is null || _bitrateProfile.Windows.Count == 0)
            return 0;
        double sum = 0, weight = 0;
        foreach (var w in _bitrateProfile.Windows)
        {
            var s = Math.Max(w.Start, start);
            var e = Math.Min(w.End, end);
            var span = e - s;
            if (span <= 0)
                continue;
            sum += w.Kbps * span;
            weight += span;
        }
        return weight > 0 ? sum / weight : 0;
    }

    /// <summary>Rótulo "· 5678 kbps" ao lado do NOME de cada capítulo na grade (item do
    /// dono): a média de bitrate REAL do vão do capítulo, medida nas janelas da curva
    /// (ponderadas pelo vão — a mesma conta do tooltip do trecho selecionado). Roda quando
    /// o perfil carrega e a cada mudança de fins (RecomputeChapterEnds); sem curva, limpa.</summary>
    private void UpdateChapterKbpsLabels()
    {
        if (_bitrateProfile is null || _bitrateProfile.Windows.Count == 0)
        {
            foreach (var c in Chapters())
                c.KbpsLabel = "";
            return;
        }
        foreach (var c in Chapters())
        {
            var avg = SelectionAverageKbps(c.StartSeconds, c.EndSeconds);
            c.KbpsLabel = avg > 0
                ? AppServices.Localizer.T("episodes.chapterKbps", avg.ToString("0", CultureInfo.InvariantCulture))
                : "";
        }
    }

    /// <summary>Ajusta as pontas do trecho às divisas JÁ EXISTENTES da grade (tolerância
    /// 0,5 s, para a divisa mais próxima de cada ponta): início que pegou 0,15s antes da
    /// emenda assume a divisa exata (01:22.150 → 01:22.256, onde o anterior termina e este
    /// começa), início que caiu 0,03s DEPOIS dela volta pra ela (senão nasce o micro-slinho
    /// "capítulo anterior termina em 45.026") e o mesmo para o fim. Sem isso nasce um
    /// micro-capítulo de centésimos entre dois capítulos, e a emenda fica torta.</summary>
    private (double Start, double End) SnapToBoundaries((double Start, double End) sel, double duration)
    {
        const double snap = 0.5;
        var boundaries = Chapters().Select(c => c.StartSeconds).Append(duration)
            .Distinct().OrderBy(x => x).ToList();

        var start = sel.Start;
        var end = sel.End;

        // início → divisa mais próxima dentro da tolerância (mantém o vão mínimo)
        double? divisaInicio = null;
        var distInicio = snap;
        foreach (var b in boundaries)
        {
            var d = Math.Abs(b - start);
            if (d <= distInicio && Math.Abs(end - b) >= BitrateMinSelectionSeconds)
            {
                divisaInicio = b;
                distInicio = d;
            }
        }
        if (divisaInicio is { } bi)
            start = bi;

        // fim → divisa mais próxima dentro da tolerância (mantém o vão mínimo)
        double? divisaFim = null;
        var distFim = snap;
        foreach (var b in boundaries)
        {
            var d = Math.Abs(b - end);
            if (d <= distFim && Math.Abs(b - start) >= BitrateMinSelectionSeconds)
            {
                divisaFim = b;
                distFim = d;
            }
        }
        if (divisaFim is { } bf)
            end = bf;

        return (start, end);
    }

    private void BtnClearBitrateSelection_Click(object sender, RoutedEventArgs e)
    {
        _bitrateSelection = null;
        BitrateChip.Visibility = Visibility.Collapsed;
        RenderBitrateProfile();
    }

    /// <summary>Divisão por cores (substituiu a Calibragem Automática): abre o MODAL DE
    /// COMPRESSÃO (0–90%) e agrupa os blocos de 1 MINUTO da barra colorida em corridas de
    /// mesma cor — cada corrida vira um capítulo TEMPORÁRIO com kbps = média ORIGINAL da
    /// cor × fração inversa da compressão (nunca em cima do valor já comprimido: re-dividir
    /// recalcula do perfil). Nunca vira marcador no arquivo final. A grade atual é
    /// SUBSTITUÍDA: em grade comum cada corrida é um capítulo; em ordenada a corrida é
    /// recortada por linha (offset virtual→corte invariante).</summary>
    private async void BtnDivideByColor_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } ep)
            return;
        var t = AppServices.Localizer;

        // a classificação por cor depende da sonda (duração) e do perfil de bitrate
        if (AppServices.Probe is null)
        {
            ShowStatus(InfoBarSeverity.Error,
                t.T("episodes.ffprobeMissingTitle"), t.T("episodes.ffprobeMissingMsg"));
            return;
        }
        if (ep.Probed is null)
            await ProbeEpisodeAsync(ep);
        if (ChaptersList.ItemsSource is not ObservableCollection<ChapterItemViewModel> col || col.Count == 0)
            return;

        var profile = _bitrateProfile;
        if (profile is null || profile.Windows.Count == 0 ||
            Math.Abs(profile.DurationSeconds - EffectiveDuration(ep)) > 0.5)
        {
            try
            {
                profile = await BuildBitrateProfileAsync(ep, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ShowStatus(InfoBarSeverity.Warning, t.T("episodes.divideByColor"), ex.Message);
                return;
            }
        }
        if (profile is null || profile.Windows.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Warning, t.T("episodes.divideByColor"),
                t.T("episodes.divide.noProfile"));
            return;
        }

        var runs = BitrateProfileService.GroupRunsByLevel(profile, blockSeconds: 60);
        if (runs.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Warning, t.T("episodes.divideByColor"),
                t.T("episodes.divide.noProfile"));
            return;
        }

        var cfg = await GetSelectedCodecConfigAsync();

        // MODAL DE COMPRESSÃO direto na divisão (pedido do dono: todo o cálculo parte
        // SEMPRE das médias ORIGINAIS das cores — re-dividir recalcula do perfil, nunca
        // do valor já comprimido da grade). 0% = médias cheias; teto de 90%.
        var exemplo = Math.Max(50, (int)Math.Round(runs[0].Kbps / 50.0) * 50);
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 90,
            StepFrequency = 1, // 1%: o dono quer escolher 88%, 89%… (não pular de 85 p/ 90)
            Value = 0,
            Header = t.T("episodes.divide.sliderHeader"),
            MinWidth = 320,
        };
        var live = new TextBlock
        {
            FontSize = 12,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
            TextWrapping = TextWrapping.Wrap,
        };
        void AtualizaPreview()
        {
            var p = (int)Math.Round(slider.Value);
            live.Text = t.T("episodes.divide.sliderValueEx", p, 100 - p,
                exemplo, Math.Max(50, (int)Math.Round(exemplo * (100 - p) / 100.0)));
        }
        slider.ValueChanged += (_, _) => AtualizaPreview();
        AtualizaPreview();

        var content = new StackPanel { Spacing = 10, MinWidth = 380 };
        content.Children.Add(new TextBlock
        {
            Text = t.T("episodes.divide.confirmMsg", col.Count, runs.Count,
                runs.Count(r => r.Level == BitrateBandLevel.Low),
                runs.Count(r => r.Level == BitrateBandLevel.Mid),
                runs.Count(r => r.Level == BitrateBandLevel.High)),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(slider);
        content.Children.Add(live);

        var confirm = new ContentDialog
        {
            Title = t.T("episodes.divide.confirmTitle"),
            Content = content,
            PrimaryButtonText = t.T("episodes.divide.confirmPrimary"),
            CloseButtonText = t.T("episodes.addDialog.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            return;

        var percento = (int)Math.Round(slider.Value);
        var fator = (100 - percento) / 100.0;

        // reconstrói a grade. Grade COMUM (tudo corta do próprio episódio): a CORRIDA
        // INTEIRA vira um capítulo — as divisas da grade antiga NÃO podem partir uma
        // mesma cor em dois capítulos (reclamação do dono: 0:59/2:29, limites de linhas
        // anteriores, partiam corridas de 1 min). Grade ORDENADA: a corrida é recortada
        // POR LINHA — um capítulo não pode encodear de dois arquivos linkados, então
        // as emendas dos arquivos continuam dividindo (necessário para os cortes).
        await Task.Yield(); // deixa o clique do dialog assentar antes de mexer na coleção
        var ordenada = ep.Ordered is { Failed: false } || col.Any(r => r.SourcePath is not null);
        var novas = new List<ChapterItemViewModel>();
        foreach (var run in runs)
        {
            // média ORIGINAL da cor (arredondada p/ 50, critério de sempre) e a compressão
            // incide SOBRE ELA — arredondamento p/ inteiro SEM passos de 50 (distorceria
            // 460 → 450); piso 50 só como guarda. 0% = média cheia, sem re-arredondar.
            var baseKbps = Math.Max(50, (int)Math.Round(run.Kbps / 50.0) * 50);
            var kbps = percento == 0 ? baseKbps : Math.Max(50, (int)Math.Round(baseKbps * fator));
            var titleKey = run.Level switch
            {
                BitrateBandLevel.Low => "episodes.divide.low",
                BitrateBandLevel.Mid => "episodes.divide.mid",
                _ => "episodes.divide.high",
            };

            if (!ordenada)
            {
                // herdando preset/CQ da linha que continha o INÍCIO da corrida
                var row = col.FirstOrDefault(r => run.Start >= r.StartSeconds - 0.001 && run.Start < r.EndSeconds)
                          ?? col.LastOrDefault();
                var piece = new ChapterItemViewModel
                {
                    Title = t.T(titleKey),
                    TimeRange = $"{FormatTime(run.Start)} → …",
                    Class = BitrateClass.Critical, // temporário = critical (nunca marcador)
                    TargetKbps = kbps,
                    TargetLabel = BuildTargetLabel(BitrateClass.Critical, kbps, row?.Cq ?? 0, cfg),
                    StartSeconds = run.Start,
                    EndSeconds = run.End,
                    CutStartSeconds = run.Start,
                    CutEndSeconds = run.End,
                    Include = true,
                    IsTemporary = true,
                    Preset = row?.Preset ?? 0,
                    Cq = row?.Cq ?? 0,
                };
                HookChapter(piece);
                novas.Add(piece);
                continue;
            }

            foreach (var row in col.ToList())
            {
                var offset = row.StartSeconds - row.CutStartSeconds;
                var from = Math.Max(run.Start, row.StartSeconds);
                var to = Math.Min(run.End, row.EndSeconds);
                if (to - from <= 0.001)
                    continue; // corrida não alcança esta linha
                var piece = new ChapterItemViewModel
                {
                    Title = t.T(titleKey),
                    TimeRange = $"{FormatTime(from)} → …",
                    Class = BitrateClass.Critical, // temporário = critical (nunca marcador)
                    TargetKbps = kbps,
                    TargetLabel = BuildTargetLabel(BitrateClass.Critical, kbps, row.Cq, cfg),
                    StartSeconds = from,
                    EndSeconds = to,
                    SourcePath = row.SourcePath,
                    CutStartSeconds = from - offset,
                    CutEndSeconds = to - offset,
                    Include = true,
                    IsTemporary = true,
                    Preset = row.Preset,
                    Cq = row.Cq,
                };
                HookChapter(piece);
                novas.Add(piece);
            }
        }
        if (novas.Count == 0)
            return;

        col.Clear();
        foreach (var piece in novas)
            col.Add(piece);
        // fins derivados + cortes recomputados + estimativa + rótulos + render do gráfico
        RecomputeChapterEnds(ep);
        // a divisão também persiste (o "Resetar Capítulos" do menu "Mais ..." volta à grade do vídeo)
        SaveChapterEdits(ep);
        await EvaluatePartFilesAsync(ep);
        ShowStatus(InfoBarSeverity.Success, t.T("episodes.divideByColor"),
            t.T("episodes.divide.done", novas.Count, runs.Count, percento, 100 - percento));
    }

    /// <summary>Cria DUAS divisas de uma vez: o trecho arrastado nasce como capítulo
    /// temporário (bitrate = média do trecho) e o resto da linha ganha um capítulo novo
    /// com a identidade do original. Respeita os invariantes da grade ordenada: o offset
    /// virtual→corte de cada linha é herdado e os fins/cortes são recomputados por
    /// RecomputeChapterEnds depois da inserção. Divisas que já existem nos limites do
    /// trecho não são duplicadas (só a divisa que falta é criada).</summary>
    private async void BtnCreateTempChapter_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _bitrateSelection is not { } sel)
            return;
        if (ChaptersList.ItemsSource is not ObservableCollection<ChapterItemViewModel> col || col.Count == 0)
            return;

        var duration = EffectiveDuration(_selected);
        sel = (Math.Clamp(sel.Start, 0, duration), Math.Clamp(sel.End, 0, duration));
        if (sel.End - sel.Start < BitrateMinSelectionSeconds)
            return;

        // linha que contém o início do trecho
        var host = col.FirstOrDefault(c => sel.Start >= c.StartSeconds - 0.001 && sel.Start < c.EndSeconds)
                   ?? col.LastOrDefault();
        if (host is null)
            return;

        var startIsDivider = col.Any(c => Math.Abs(c.StartSeconds - sel.Start) < 0.001);
        var endIsDivider = col.Any(c => Math.Abs(c.StartSeconds - sel.End) < 0.001) || sel.End >= duration - 0.001;
        if (startIsDivider && endIsDivider)
        {
            ShowStatus(InfoBarSeverity.Warning, AppServices.Localizer.T("episodes.bitrate.noopTitle"),
                AppServices.Localizer.T("episodes.bitrate.noopMsg"));
            return;
        }

        var t = AppServices.Localizer;
        var avg = SelectionAverageKbps(sel.Start, sel.End);
        var kbps = Math.Max(50, (int)Math.Round(avg / 50.0) * 50);
        var tempIndex = col.Count(c => c.IsTemporary) + 1;
        var offset = host.StartSeconds - host.CutStartSeconds;
        var cfg = await GetSelectedCodecConfigAsync();

        // o trecho temporário em si — quando o início já é divisa, ele SUBSTITUI a linha
        // do host (que começa exatamente ali), virando temporária com o bitrate do trecho
        var chapterA = new ChapterItemViewModel
        {
            Number = host.Number,
            Title = t.T("episodes.bitrate.tempTitle", tempIndex),
            TimeRange = $"{FormatTime(sel.Start)} → …",
            Class = BitrateClass.Critical,
            TargetKbps = kbps,
            TargetLabel = BuildTargetLabel(BitrateClass.Critical, kbps, host.Cq, cfg),
            StartSeconds = sel.Start,
            EndSeconds = sel.End,
            SourcePath = host.SourcePath,
            CutStartSeconds = sel.Start - offset,
            CutEndSeconds = sel.End - offset,
            Include = true,
            IsTemporary = true,
            Preset = host.Preset,
            Cq = host.Cq,
        };
        HookChapter(chapterA);

        // o resto da linha original — mantém título/classe/bitrate/marcações do host
        ChapterItemViewModel? chapterB = null;
        if (!endIsDivider)
        {
            chapterB = new ChapterItemViewModel
            {
                Title = host.Title,
                TimeRange = $"{FormatTime(sel.End)} → …",
                Class = host.Class,
                TargetKbps = host.TargetKbps,
                TargetLabel = BuildTargetLabel(host.Class, host.TargetKbps, host.Cq, cfg),
                StartSeconds = sel.End,
                EndSeconds = host.EndSeconds,
                SourcePath = host.SourcePath,
                CutStartSeconds = sel.End - offset,
                CutEndSeconds = host.CutEndSeconds,
                Include = host.Include,
                IsTemporary = host.IsTemporary,
                Preset = host.Preset,
                Cq = host.Cq,
            };
            HookChapter(chapterB);
        }

        await Task.Yield(); // deixa o clique do chip assentar antes de mexer na coleção
        var before = SnapshotChapters(col);
        var hostIndex = col.IndexOf(host);
        if (startIsDivider)
        {
            col[hostIndex] = chapterA;
            if (chapterB is not null)
                col.Insert(hostIndex + 1, chapterB);
        }
        else
        {
            col.Insert(hostIndex + 1, chapterA);
            if (chapterB is not null)
                col.Insert(hostIndex + 2, chapterB);
        }

        RecomputeChapterEnds(_selected);
        SaveChapterEdits(_selected);
        // inserir no meio RENUMERA os seguintes — as partes já encodeadas acompanham
        await SyncPartFileNamesAsync(_selected, before);

        _bitrateSelection = null;
        BitrateChip.Visibility = Visibility.Collapsed;
        ShowStatus(InfoBarSeverity.Success, t.T("episodes.bitrate.createdTitle"),
            t.T("episodes.bitrate.created", FormatTime(sel.Start), FormatTime(sel.End), kbps));
    }

    // ---- Status das partes no disco (✓ tempo bate · ✗ não bate, clicável p/ remover) ----

    /// <summary>Cache de duração das partes por caminho+mtime: a grade reavalia os status a
    /// cada edição/reordenação e re-probe todos os arquivos a cada mudança seria caro.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string, (DateTime Mtime, double Duration)> PartProbeCache = new();

    /// <summary>Para cada capítulo, olha a parte correspondente na pasta de trabalho
    /// (AnimeBatch/{base}/NN - Título - base.mkv): sem arquivo = sem ícone; com arquivo,
    /// ✓ quando a duração do arquivo bate com a do capítulo, ✗ vermelho quando não bate.</summary>
    private async Task EvaluatePartFilesAsync(EpisodeViewModel? ep)
    {
        if (ep is null || AppServices.Probe is null)
            return;
        var baseName = Path.GetFileNameWithoutExtension(ep.FullPath);
        var root = AppServices.GetOutputDirectory();
        // Snapshot antes do loop: o await da sonda pausa o foreach e a grade muda
        // (criar temporário insere DUAS divisas) → "Collection was modified".
        foreach (var c in ep.Chapters.ToList())
        {
            double? fileDuration = null;
            var path = JobPaths.PartPath(root, baseName, c.Number, c.Title);
            if (File.Exists(path))
                fileDuration = await ProbePartDurationAsync(path).ConfigureAwait(true);

            c.FileStatus = fileDuration is null
                ? PartFileStatus.None
                : Math.Abs(fileDuration.Value - (c.EndSeconds - c.StartSeconds)) <= 0.5
                    ? PartFileStatus.Ok
                    : PartFileStatus.Mismatch;
        }
    }

    private async Task<double?> ProbePartDurationAsync(string path)
    {
        var mtime = File.GetLastWriteTimeUtc(path);
        var key = path.ToUpperInvariant();
        if (PartProbeCache.TryGetValue(key, out var cached) && cached.Mtime == mtime)
            return cached.Duration;

        EpisodeInfo info;
        try
        {
            info = await AppServices.Probe!.ProbeAsync(path).ConfigureAwait(true);
        }
        catch
        {
            return null; // arquivo travado/corrompido — sem veredito por enquanto
        }
        PartProbeCache[key] = (mtime, info.DurationSeconds);
        return info.DurationSeconds;
    }

    /// <summary>Clique no ✗ vermelho: a parte existe mas o tempo não bate com o capítulo —
    /// pergunta se o usuário quer remover o arquivo da pasta.</summary>
    private async void RemovePartFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ChapterItemViewModel c } || _selected is null)
            return;
        var t = AppServices.Localizer;
        var baseName = Path.GetFileNameWithoutExtension(_selected.FullPath);
        var path = JobPaths.PartPath(AppServices.GetOutputDirectory(), baseName, c.Number, c.Title);
        if (!File.Exists(path))
        {
            await EvaluatePartFilesAsync(_selected);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = t.T("episodes.partRemoveTitle"),
            Content = t.T("episodes.partRemoveMsg", path, FormatTime(c.EndSeconds - c.StartSeconds)),
            PrimaryButtonText = t.T("episodes.partRemoveYes"),
            CloseButtonText = t.T("episodes.addDialog.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, path, ex.Message);
        }
        PartProbeCache.TryRemove(path.ToUpperInvariant(), out _);
        await EvaluatePartFilesAsync(_selected);
    }

    // ---- Renomeação das partes no disco quando a grade muda de numeração ----

    /// <summary>Posição de um capítulo ANTES de uma mudança na grade: a referência do VM é
    /// a identidade — título repetido ("Episode" ×3) não permite casar por título/número.</summary>
    private sealed record ChapterSnapshot(ChapterItemViewModel Chapter, int Number, string Title);

    private static List<ChapterSnapshot> SnapshotChapters(ObservableCollection<ChapterItemViewModel> col) =>
        [.. col.Select(c => new ChapterSnapshot(c, c.Number, c.Title))];

    /// <summary>Renomeia no disco as partes dos capítulos que mudaram de número/título
    /// (inserir no meio renumera os seguintes; editar posição/título também move o nome).
    /// Usa o plano de duas fases do PartRenames: sem colisão quando um destino é origem
    /// de outro movimento. Arquivo ausente ou destino ocupado por estranho: pula.
    /// Serve para as DUAS grades — col = a coleção que mudou.</summary>
    private async Task SyncPartFileNamesAsync(
        EpisodeViewModel? ep, IReadOnlyList<ChapterSnapshot> before,
        ObservableCollection<ChapterItemViewModel>? col = null)
    {
        col ??= ChaptersList.ItemsSource as ObservableCollection<ChapterItemViewModel>;
        if (ep is null || col is null || before.Count == 0)
            return;

        var baseName = Path.GetFileNameWithoutExtension(ep.FullPath);
        var dir = JobPaths.WorkDirectory(AppServices.GetOutputDirectory(), baseName);
        var renames = new List<(string From, string To)>();
        foreach (var c in col)
        {
            var old = before.FirstOrDefault(b => ReferenceEquals(b.Chapter, c));
            if (old is null)
                continue; // capítulo novo — não tem arquivo de onde vir
            var from = JobPaths.PartFileName(old.Number, old.Title, baseName);
            var to = JobPaths.PartFileName(c.Number, c.Title, baseName);
            if (!string.Equals(from, to, StringComparison.Ordinal))
                renames.Add((from, to));
        }

        foreach (var (from, to) in PartRenames.Plan(renames))
        {
            var fromPath = Path.Combine(dir, from);
            var toPath = Path.Combine(dir, to);
            try
            {
                if (!File.Exists(fromPath) || File.Exists(toPath))
                    continue; // destino ocupado por arquivo que não é da grade — não pisa
                File.Move(fromPath, toPath);
                PartProbeCache.TryRemove(fromPath.ToUpperInvariant(), out _);
            }
            catch (Exception ex)
            {
                ShowStatus(InfoBarSeverity.Error, toPath, ex.Message);
            }
        }

        await EvaluatePartFilesAsync(ep);
    }

    /// <summary>Opções de preset do modal: 0 = "usa o da configuração"; depois 1..N na faixa
    /// do codec selecionado (NVENC p1–p7; SVT/Av1an 1–13).</summary>
    private (List<string> Labels, int MaxPreset) PresetOptions(CodecEncodeConfig cfg)
    {
        var max = cfg.Code.StartsWith("nvenc", StringComparison.Ordinal) ? 7 : 13;
        var labels = new List<string> { AppServices.Localizer.T("episodes.addDialog.presetDefault") };
        for (var i = 1; i <= max; i++)
            labels.Add(i.ToString());
        return (labels, max);
    }

    private async void EditChapter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ChapterItemViewModel item })
            return;
        var col = FindOwningCollection(item);
        if (col is null)
            return;

        var t = AppServices.Localizer;
        var cfg = await GetSelectedCodecConfigAsync();
        var title = new TextBox { Header = t.T("episodes.addDialog.name"), Text = item.Title };
        var start = new TextBox { Header = t.T("episodes.addDialog.start"), Text = FormatTime(item.StartSeconds) };
        var (presetLabels, presetMax) = PresetOptions(cfg);
        var preset = new ComboBox
        {
            Header = t.T("episodes.addDialog.preset"),
            MinWidth = 220,
            ItemsSource = presetLabels,
            SelectedIndex = item.Preset > 0 ? Math.Min(item.Preset, presetMax) : 0,
        };
        // CQ configurado no codec → o campo do capítulo é o Quality; senão, o bitrate alvo
        var quality = cfg.UseConstantQuality
            ? null
            : new NumberBox
            {
                Header = t.T("episodes.addDialog.kbps"),
                Value = item.TargetKbps,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                SmallChange = 50,
                Minimum = 0,
            };
        var cq = cfg.UseConstantQuality
            ? new NumberBox
            {
                Header = t.T("episodes.addDialog.quality"),
                Value = item.Cq > 0 ? item.Cq : cfg.Cq,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                SmallChange = 1,
                Minimum = 0,
                Maximum = 63,
            }
            : null;
        var temporary = new CheckBox
        {
            Content = t.T("episodes.addDialog.temporary"),
            IsChecked = item.IsTemporary,
        };
        var error = new TextBlock
        {
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var classHint = new TextBlock
        {
            FontSize = 12,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
            Visibility = Visibility.Collapsed,
        };
        // classificar ao digitar: renomear para "Abertura 2" etc. reclassifica na
        // hora e adota o kbps padrão da série
        title.TextChanged += (_, _) =>
        {
            var cls = ChapterService.Classify(title.Text, KeywordsForClassify());
            classHint.Text = t.T("episodes.addDialog.classHint", ClassLabel(cls));
            classHint.Visibility = cls == BitrateClass.Episode ? Visibility.Collapsed : Visibility.Visible;
            if (cls != BitrateClass.Episode && quality is { } box)
                box.Value = KbpsFor(cls, _selected?.Series);
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(title);
        panel.Children.Add(classHint);
        panel.Children.Add(start);
        panel.Children.Add(preset);
        if (quality is not null)
            panel.Children.Add(quality);
        if (cq is not null)
            panel.Children.Add(cq);
        panel.Children.Add(temporary);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = t.T("episodes.editDialog.title"),
            Content = panel,
            CloseButtonText = t.T("episodes.addDialog.cancel"),
            PrimaryButtonText = t.T("episodes.editDialog.save"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var duration = EffectiveDuration(_selected!);
            if (!TryParseTime(start.Text, out var startSeconds) ||
                startSeconds < 0 || startSeconds >= duration)
            {
                args.Cancel = true;
                error.Text = t.T("episodes.addDialog.invalidRange", FormatTime(duration));
                error.Visibility = Visibility.Visible;
                return;
            }
            var clash = col.FirstOrDefault(c => c != item && Math.Abs(c.StartSeconds - startSeconds) < 0.001);
            if (clash is not null)
            {
                args.Cancel = true;
                // colisão real: 0:41.000 é exatamente onde o capítulo seguinte começa —
                // para mover a divisão entre os dois, edita-se o capítulo DEPOIS da divisa
                error.Text = t.T("episodes.addDialog.invalidDuplicate", FormatTime(startSeconds), clash.Title);
                error.Visibility = Visibility.Visible;
                return;
            }

            var presetValue = preset.SelectedIndex > 0 ? preset.SelectedIndex : 0;
            var kbpsValue = quality is { } q && !double.IsNaN(q.Value) ? (int)q.Value : item.TargetKbps;
            var cqValue = cq is { } c && !double.IsNaN(c.Value) ? (int)c.Value : 0;
            var newTitle = string.IsNullOrWhiteSpace(title.Text) ? item.Title : title.Text.Trim();
            // o título decide a classe — renomear p/ "Abertura" vira abertura
            var chapterClass = ChapterService.Classify(newTitle, KeywordsForClassify());

            await Task.Yield(); // deixa o dialog fechar antes de mexer na coleção

            // substitui e REORDENA pelo novo início (a ordem da grade é a linha do tempo);
            // os fins de toda a grade são derivados de novo
            var index = col.IndexOf(item);
            if (index < 0)
                return;

            // offset virtual→corte é invariante por linha (capítulos ordenados): mover a
            // divisa desloca o corte dentro do arquivo de origem na mesma medida
            var cutOffset = item.StartSeconds - item.CutStartSeconds;
            var updated = new ChapterItemViewModel
            {
                Number = item.Number,
                Title = newTitle,
                TimeRange = $"{FormatTime(startSeconds)} → …",
                Class = chapterClass,
                TargetKbps = kbpsValue,
                TargetLabel = BuildTargetLabel(chapterClass, kbpsValue, cqValue, await GetSelectedCodecConfigAsync()),
                StartSeconds = startSeconds,
                EndSeconds = duration,
                SourcePath = item.SourcePath,
                CutStartSeconds = startSeconds - cutOffset,
                CutEndSeconds = duration - cutOffset,
                Include = item.Include,
                IsTemporary = temporary.IsChecked == true,
                Preset = presetValue,
                Cq = cqValue,
            };
            HookChapter(updated);
            var before = SnapshotChapters(col);
            col.Remove(item);
            var insertAt = col.Count;
            for (var i = 0; i < col.Count; i++)
            {
                if (col[i].StartSeconds > startSeconds)
                {
                    insertAt = i;
                    break;
                }
            }
            col.Insert(insertAt, updated);
            RecomputeChapterEnds(_selected, [.. col]);
            SaveChapterEdits(_selected);
            // o kbps do capítulo vira o padrão da série (próxima encode parte daí)
            await ApplySeriesKbpsWriteBackAsync(updated);
            // editar título/posição muda o NOME da parte — o arquivo acompanha
            await SyncPartFileNamesAsync(_selected, before, col);
        };

        _ = dialog.ShowAsync();
    }

    private async void BtnAddChapter_Click(object sender, RoutedEventArgs e)
    {
        if (ChaptersList.ItemsSource is not ObservableCollection<ChapterItemViewModel>)
            return;

        var t = AppServices.Localizer;
        var cfg = await GetSelectedCodecConfigAsync();
        var query = new TextBox { PlaceholderText = t.T("episodes.newChapter"), Text = t.T("episodes.newChapter") };
        var start = new TextBox { PlaceholderText = "0:00.000" };
        var last = Chapters().LastOrDefault();
        if (last is not null)
            start.Text = FormatTime(last.StartSeconds);
        var (presetLabels, presetMax) = PresetOptions(cfg);
        var preset = new ComboBox
        {
            Header = t.T("episodes.addDialog.preset"),
            MinWidth = 220,
            ItemsSource = presetLabels,
            SelectedIndex = 0,
        };
        var kbps = cfg.UseConstantQuality
            ? null
            : new NumberBox
            {
                Value = _selected?.Series?.EpisodeKbps ?? DefaultEpisodeKbps,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                SmallChange = 50,
                Minimum = 0,
            };
        var cq = cfg.UseConstantQuality
            ? new NumberBox
            {
                Header = t.T("episodes.addDialog.quality"),
                Value = cfg.Cq,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                SmallChange = 1,
                Minimum = 0,
                Maximum = 63,
            }
            : null;
        if (kbps is not null)
            kbps.Header = t.T("episodes.addDialog.kbps");
        var classHint = new TextBlock
        {
            FontSize = 12,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
            Visibility = Visibility.Collapsed,
        };
        // classificar ao digitar: "Abertura"/"ending" etc. adotam o kbps padrão da série na hora
        query.TextChanged += (_, _) =>
        {
            var cls = ChapterService.Classify(query.Text, KeywordsForClassify());
            classHint.Text = t.T("episodes.addDialog.classHint", ClassLabel(cls));
            classHint.Visibility = cls == BitrateClass.Episode ? Visibility.Collapsed : Visibility.Visible;
            if (cls != BitrateClass.Episode && kbps is { } box)
                box.Value = KbpsFor(cls, _selected?.Series);
        };
        var temporary = new CheckBox { Content = t.T("episodes.addDialog.temporary") };
        var temporaryHint = new TextBlock
        {
            Text = t.T("episodes.addDialog.temporaryHint"),
            FontSize = 12,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
            TextWrapping = TextWrapping.Wrap,
        };
        var error = new TextBlock { Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(query);
        panel.Children.Add(classHint);
        panel.Children.Add(start);
        panel.Children.Add(preset);
        if (kbps is not null)
            panel.Children.Add(kbps);
        if (cq is not null)
            panel.Children.Add(cq);
        panel.Children.Add(temporary);
        panel.Children.Add(temporaryHint);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            Title = t.T("episodes.addDialog.title"),
            Content = panel,
            CloseButtonText = t.T("episodes.addDialog.cancel"),
            PrimaryButtonText = t.T("episodes.addDialog.add"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            // SÓ tempo inicial: o final vira o início do próximo capítulo (último = fim do vídeo)
            var duration = EffectiveDuration(_selected!);
            if (!TryParseTime(start.Text, out var startSeconds) ||
                startSeconds < 0 || startSeconds >= duration)
            {
                args.Cancel = true;
                error.Text = t.T("episodes.addDialog.invalidRange", FormatTime(duration));
                error.Visibility = Visibility.Visible;
                return;
            }
            var clash = Chapters().FirstOrDefault(c => Math.Abs(c.StartSeconds - startSeconds) < 0.001);
            if (clash is not null)
            {
                args.Cancel = true;
                error.Text = t.T("episodes.addDialog.invalidDuplicate", FormatTime(startSeconds), clash.Title);
                error.Visibility = Visibility.Visible;
                return;
            }

            var presetValue = preset.SelectedIndex > 0 ? preset.SelectedIndex : 0;
            var kbpsValue = kbps is { } k && !double.IsNaN(k.Value) ? (int)k.Value : DefaultEpisodeKbps;
            var cqValue = cq is { } c && !double.IsNaN(c.Value) ? (int)c.Value : 0;
            var chapterTitle = string.IsNullOrWhiteSpace(query.Text) ? t.T("episodes.newChapter") : query.Text.Trim();
            // o título decide a classe (abertura/encerramento/etc.), igual na sonda do vídeo
            var chapterClass = ChapterService.Classify(chapterTitle, KeywordsForClassify());
            var chapter = new ChapterItemViewModel
            {
                Title = chapterTitle,
                TimeRange = $"{FormatTime(startSeconds)} → …",
                Class = chapterClass,
                TargetKbps = kbpsValue,
                TargetLabel = BuildTargetLabel(chapterClass, kbpsValue, cqValue, await GetSelectedCodecConfigAsync()),
                StartSeconds = startSeconds,
                EndSeconds = duration,
                IsTemporary = temporary.IsChecked == true,
                Preset = presetValue,
                Cq = cqValue,
            };
            HookChapter(chapter);

            await Task.Yield(); // deixa o dialog fechar antes de mexer na coleção
            if (ChaptersList.ItemsSource is ObservableCollection<ChapterItemViewModel> col)
            {
                var before = SnapshotChapters(col);
                // entra na posição cronológica — a ordem da grade é a linha do tempo
                var insertAt = col.Count;
                for (var i = 0; i < col.Count; i++)
                {
                    if (col[i].StartSeconds > startSeconds)
                    {
                        insertAt = i;
                        break;
                    }
                }
                col.Insert(insertAt, chapter);
                RecomputeChapterEnds(_selected);
                // adicionar/editar capítulo cria a grade salva do episódio (chapters-edits)
                SaveChapterEdits(_selected);
                // o kbps do capítulo vira o padrão da série (próxima encode parte daí)
                await ApplySeriesKbpsWriteBackAsync(chapter);
                // inserir no meio RENUMERA os seguintes — as partes já encodeadas
                // acompanham ("04 - Episode" vira "05 - Episode", e assim por diante)
                await SyncPartFileNamesAsync(_selected, before);
            }
        };

        _ = dialog.ShowAsync();
    }

    /// <summary>Aceita "ss.fff", "mm:ss(.fff)" e "hh:mm:ss(.fff)" — minutos e segundos por intuição, não TimeSpan.</summary>
    private static bool TryParseTime(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var v = text.Trim();
        var parts = v.Split(':');
        if (parts.Length is < 1 or > 3)
            return false;

        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
                return false;
            total = total * 60 + value;
        }

        seconds = total;
        return true;
    }

    // ---------- estimativa de tamanho ----------

    private void UpdateSizeEstimateLabels(double videoBytes)
    {
        var t = AppServices.Localizer;
        SizeVideoLine.Text = t.T("episodes.sizeVideo", videoBytes > 0 ? Ui.FormatSize((long)videoBytes) : "—");
    }

    private async Task UpdateSizeEstimateAsync()
    {
        var selected = Chapters().Where(c => c.Include).ToList();
        var totalDuration = selected.Sum(c => Math.Max(0, c.EndSeconds - c.StartSeconds));

        var cfg = await GetSelectedCodecConfigAsync();
        var cqMode = cfg.UseConstantQuality;

        // kbps × segundos / 8 = kilobytes do trecho (só vídeo). No modo CQ não dá pra estimar.
        var videoKb = cqMode
            ? 0
            : selected.Sum(c => c.TargetKbps * Math.Max(0, c.EndSeconds - c.StartSeconds) / 8.0);
        var audioKb = AudioKbps * totalDuration / 8.0;

        var t = AppServices.Localizer;
        // No modo CQ não há bitrate → sem estimativa de vídeo e sem total
        SizeVideoLine.Text = t.T("episodes.sizeVideo", cqMode ? "—" : Ui.FormatSize((long)(videoKb * 1024)));
        SizeAudioLine.Text = t.T("episodes.sizeAudio", Ui.FormatSize((long)(audioKb * 1024)));
        SizeTotalLine.Text = cqMode ? "—" : t.T("episodes.sizeTotal", Ui.FormatSize((long)((videoKb + audioKb) * 1024)));
    }

    // ---------- enfileirar ----------

    private void BtnEnqueue_Click(object sender, RoutedEventArgs e) =>
        Ui.Safe(EnqueueCheckedAsync, ex => ShowStatus(InfoBarSeverity.Error,
            AppServices.Localizer.T("episodes.enqueue"), ex.Message));

    /// <summary>Probe serial dos episódios marcados + gravação dos jobs no banco.</summary>
    private async Task EnqueueCheckedAsync()
    {
        if (AppServices.Probe is null)
        {
            ShowStatus(InfoBarSeverity.Error, AppServices.Localizer.T("episodes.ffprobeMissingTitle"), null);
            return;
        }

        var checkedEpisodes = _episodes.Where(x => x.Include).ToList();
        if (checkedEpisodes.Count == 0)
        {
            ShowStatus(InfoBarSeverity.Warning,
                AppServices.Localizer.T("episodes.markFiles"),
                AppServices.Localizer.T("episodes.markFilesHint"));
            return;
        }

        var (mode, model, height, codec) = UpscaleSelection();
        BtnEnqueue.IsEnabled = false;
        var totalParts = 0;
        var enqueued = 0;
        var registered = 0;
        var totalReused = 0;
        var upscaleBlocked = 0;
        var av1anBlocked = 0;
        var cutErrors = new List<string>();

        foreach (var ep in checkedEpisodes)
        {
            await ProbeEpisodeAsync(ep);
            if (ep.Probed is null)
                continue; // falhou o probe — pula e segue

            // Ordem de exibição da lista (com edições do usuário) é a ordem das partes;
            // capítulos originais do arquivo NÃO vão pro arquivo gerado.
            if (ep.Chapters.Count == 0)
                continue;

            // Capítulos ordenados + upscale ainda não combinam: o plano de upscale usa
            // fps/dimensão do EPISÓDIO e as partes linkadas têm fps próprio (CLOP/CLED).
            if (mode != UpscaleMode.None && ep.Ordered is { Failed: false })
            {
                upscaleBlocked++;
                continue;
            }

            // Av1an não participa de capítulos ordenados: ele assume UM arquivo de origem e
            // não garante saída CFR uniforme — e a trilha única do merge exige isso. Barra na
            // fila (o QueueRunner segue com a falha explícita para jobs antigos que escaparem).
            if (codec.StartsWith("av1an", StringComparison.Ordinal) && ep.Ordered is { Failed: false })
            {
                av1anBlocked++;
                continue;
            }

            var wasUnknown = ep.Series is null;
            var series = await EnsureSeriesAsync(ep);
            if (wasUnknown)
                registered++;

            var job = new Job
            {
                SourcePath = ep.FullPath,
                SeriesName = series.Name,
                EpisodeKbps = series.EpisodeKbps,
                OpeningKbps = series.OpeningKbps,
                EndingKbps = series.EndingKbps,
                UpscaleMode = mode,
                UpscaleModel = mode == UpscaleMode.None ? null : model,
                UpscaleTargetHeight = mode == UpscaleMode.None ? null : height,
                VideoCodec = codec,
            };

            // Order = número do capítulo NA GRADE (c.Number, renumerado a cada edição) — não a
            // sequência dos marcados: a parte sai "02 - Intro…" igual ao capítulo de origem e
            // dois jobs parciais do mesmo episódio não sobrescrevem o "01" um do outro.
            //
            // Capítulos MARCADOS viram partes a encodear. Capítulos DESMARCADOS cuja parte já
            // existe na pasta de trabalho são ADOTADOS como Done — o merge final junta tudo
            // (comportamento do script original), e converter um capítulo isolado não gera
            // mais um arquivo final só com aquele pedaço.
            var baseName = Path.GetFileNameWithoutExtension(ep.FullPath);
            var reused = 0;

            // grade atual = partes (temporários incluídos — cada um encodeia com o bitrate
            // próprio e nunca vira capítulo no final). Os cortes são os da grade.
            var parts = BuildEnqueueParts(ep);
            // os cortes (tempos dentro de cada arquivo de origem) precisam caber neles —
            // divisa movida além da duração do arquivo geraria -ss/-t fora do vídeo
            var cutError = await ValidateOrderedCutsAsync(ep, parts);
            if (cutError is not null)
            {
                cutErrors.Add(cutError);
                continue;
            }

            foreach (var c in parts)
            {
                var partPath = JobPaths.PartPath(AppServices.GetOutputDirectory(), baseName, c.Number, c.Title);
                var alreadyEncoded = !c.Include && File.Exists(partPath);
                if (!c.Include && !alreadyEncoded)
                    continue; // não marcado e sem parte pronta — não entra no job

                if (alreadyEncoded)
                    reused++;

                job.Items.Add(new JobItem
                {
                    Order = c.Number,
                    State = alreadyEncoded ? JobItemState.Done : JobItemState.Pending,
                    OutputPath = alreadyEncoded ? partPath : null,
                    Title = c.Title,
                    // o JobItem carrega os CORTES (o -ss/-t corta dentro de SourcePath); o
                    // tempo virtual da grade é reconstruído no merge (capítulos cumulativos)
                    StartSeconds = c.CutStartSeconds,
                    EndSeconds = c.CutEndSeconds,
                    SourcePath = c.SourcePath,
                    Class = c.Class,
                    TargetKbps = c.TargetKbps,
                    IsTemporary = c.IsTemporary,
                    Preset = c.Preset > 0 ? c.Preset : null,
                    Cq = c.Cq > 0 ? c.Cq : null,
                });
            }

            if (job.Items.Count == 0)
                continue;

            await AppServices.Jobs.AddAsync(job);
            enqueued++;
            totalParts += job.Items.Count;
            totalReused += reused;
        }

        BtnEnqueue.IsEnabled = true;
        var t = AppServices.Localizer;
        var upscaleInfo = mode == UpscaleMode.None ? "" : t.T("episodes.upscaleInfo", model, height);
        EnqueueStatus.Text = enqueued == 0
            ? t.T("episodes.nothingEnqueued")
            : t.T("episodes.enqueued", enqueued, totalParts, upscaleInfo) +
              (registered > 0 ? t.T("episodes.newSeries", registered) : "") +
              (totalReused > 0 ? t.T("episodes.reused", totalReused) : "") +
              (upscaleBlocked > 0 ? " " + t.T("episodes.orderedUpscaleBlocked", upscaleBlocked) : "") +
              (av1anBlocked > 0 ? " " + t.T("episodes.orderedAv1anBlocked", av1anBlocked) : "");

        ShowStatus(enqueued == 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            enqueued == 0 ? t.T("episodes.nothingEnqueued") : t.T("queue.title"),
            EnqueueStatus.Text);

        // erros de corte ficam por ÚLTIMO (o InfoBar é single-slot e o status de sucesso
        // os apagaria) — é o erro que o usuário precisa ver para ajustar a grade
        if (cutErrors.Count > 0)
            ShowStatus(InfoBarSeverity.Error, t.T("episodes.orderedCutInvalidTitle"),
                string.Join(Environment.NewLine, cutErrors));
    }

    /// <summary>Confere que os cortes das partes (tempos dentro de cada arquivo de origem)
    /// cabem nos arquivos: início negativo ou fim além da duração = divisa movida demais na
    /// grade. Em episódio ORDENADO vale para TODAS as linhas — as do próprio episódio também
    /// têm offset ≠ 0 (corte virtual vazia aqui gerou -ss além do EOF e SVT morrendo com
    /// -22). Episódio comum: cortes == tempos virtuais, nada a checar. Devolve a mensagem de
    /// erro do episódio ou null.</summary>
    private async Task<string?> ValidateOrderedCutsAsync(EpisodeViewModel ep, List<EnqueuePart> parts)
    {
        var ordered = ep.Ordered is { Failed: false };
        if (!ordered && parts.All(p => p.SourcePath is null))
            return null;

        var t = AppServices.Localizer;
        var durations = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parts)
        {
            var source = p.SourcePath ?? ep.FullPath;
            if (p.CutStartSeconds < -0.001)
                return t.T("episodes.orderedCutInvalid", p.Title,
                    $"{FormatTime(p.CutStartSeconds)} → {FormatTime(p.CutEndSeconds)}",
                    Path.GetFileName(source), "0:00");
            if (!durations.TryGetValue(source, out var sourceDuration))
            {
                try
                {
                    sourceDuration = (await AppServices.Probe!.ProbeAsync(source)).DurationSeconds;
                }
                catch (Exception ex)
                {
                    return t.T("episodes.orderedCutProbeFail", Path.GetFileName(source), ex.Message);
                }
                durations[source] = sourceDuration;
            }
            if (p.CutEndSeconds > sourceDuration + 0.5)
                return t.T("episodes.orderedCutInvalid", p.Title,
                    $"{FormatTime(p.CutStartSeconds)} → {FormatTime(p.CutEndSeconds)}",
                    Path.GetFileName(source), FormatTime(sourceDuration));
        }
        return null;
    }

    /// <summary>Parte a enfileirar — espelha a linha da grade (o loop de criação de JobItem
    /// não consome o VM direto). StartSeconds/EndSeconds = tempo VIRTUAL no arquivo final
    /// (é o que vira capítulo/rodapé); CutStart/CutEnd = corte dentro de SourcePath (é o que
    /// vai pro -ss/-t). Grades comuns: os dois pares são iguais.</summary>
    private sealed record EnqueuePart(
        int Number, string Title, double StartSeconds, double EndSeconds, int TargetKbps,
        bool Include, bool IsTemporary, int Preset, int Cq, BitrateClass Class,
        string? SourcePath = null, double CutStartSeconds = 0, double CutEndSeconds = 0);

    private static List<EnqueuePart> BuildEnqueueParts(EpisodeViewModel ep) =>
        [.. ep.Chapters.Select(c => new EnqueuePart(c.Number, c.Title, c.StartSeconds, c.EndSeconds,
            c.TargetKbps, c.Include, c.IsTemporary, c.Preset, c.Cq, c.Class, c.SourcePath,
            c.CutStartSeconds, c.CutEndSeconds))];

    private static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss\.fff") : ts.ToString(@"m\:ss\.fff");
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string? message)
    {
        StatusInfo.Severity = severity;
        StatusInfo.Title = title;
        StatusInfo.Message = message ?? "";
        StatusInfo.IsOpen = true;
    }
}
