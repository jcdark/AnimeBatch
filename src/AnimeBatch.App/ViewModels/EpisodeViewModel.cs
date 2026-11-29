using AnimeBatch.App.Services;
using AnimeBatch.Core.Models;
using AnimeBatch.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AnimeBatch.App.ViewModels;

public partial class EpisodeViewModel : ObservableObject
{
    public string FileName { get; }
    public string FullPath { get; }
    public EpisodeInfo? Probed { get; set; }
    public Series? Series { get; set; }

    /// <summary>Resolução dos capítulos ordenados deste episódio (opening/ending linkados
    /// por ChapterSegmentUID a outros MKVs da pasta). Null = arquivo comum. Failed = havia
    /// link mas faltou o arquivo — grade cai na guarda de capítulo único.</summary>
    public OrderedResolution? Ordered { get; set; }

    /// <summary>Marcado = vai pra fila quando o usuário clicar em "Enfileirar selecionados".</summary>
    [ObservableProperty]
    public partial bool Include { get; set; }

    [ObservableProperty]
    public partial string MatchLabel { get; set; } = "";

    [ObservableProperty]
    public partial string Info { get; set; } = "";

    /// <summary>Este episódio tem grade editada salva (arquivo em chapters-edits) —
    /// o "Resetar Capítulos" do menu "Mais ..." fica habilitado.</summary>
    [ObservableProperty]
    public partial bool HasChapterEdits { get; set; }

    [ObservableProperty]
    public partial System.Collections.ObjectModel.ObservableCollection<ChapterItemViewModel> Chapters { get; set; } = new();

    public EpisodeViewModel(string fullPath)
    {
        FullPath = fullPath;
        FileName = System.IO.Path.GetFileName(fullPath);
    }
}

/// <summary>Estado da PARTE no disco para o capítulo: nenhum arquivo, arquivo cujo tempo
/// bate com o capítulo (✓) ou arquivo com tempo diferente (✗ — removível pela lista).</summary>
public enum PartFileStatus
{
    None,
    Ok,
    Mismatch,
}

public partial class ChapterItemViewModel : ObservableObject
{
    [ObservableProperty]
    public partial bool Include { get; set; } = true;

    /// <summary>Posição na lista (renumerada ao mover/adicionar/remover).</summary>
    [ObservableProperty]
    public partial int Number { get; set; }

    public string Title { get; init; } = "";

    /// <summary>Rótulo da classe/bitrate — muda quando o codec alterna entre CQ e taxa de bits.</summary>
    [ObservableProperty]
    public partial string TargetLabel { get; set; } = "";

    public BitrateClass Class { get; init; }
    public int TargetKbps { get; init; }
    public double StartSeconds { get; init; }

    /// <summary>Arquivo de origem do corte (capítulos ordenados: opening/ending cortam de
    /// OUTRO mkv da pasta). Null = o próprio episódio.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Tempos de corte DENTRO do arquivo de origem (capítulos ordenados; nas grades
    /// comuns são iguais a StartSeconds/EndSeconds, que passam a ser a linha do tempo VIRTUAL
    /// do arquivo final). O offset Start−CutStart é invariante por linha: mover uma divisa no
    /// tempo virtual desloca o corte do lado de cada arquivo na mesma medida.</summary>
    public double CutStartSeconds { get; set; }
    public double CutEndSeconds { get; set; }

    /// <summary>Final derivado (início do próximo capítulo / fim do vídeo) — muda quando a
    /// grade é editada; binding OneWay na grade de capítulos.</summary>
    [ObservableProperty]
    public partial double EndSeconds { get; set; }

    /// <summary>"0:00 → 12:34" — recalculado junto com o fim derivado.</summary>
    [ObservableProperty]
    public partial string TimeRange { get; set; } = "";

    /// <summary>Preset do encode só deste capítulo (0 = usa o da config do codec).</summary>
    [ObservableProperty]
    public partial int Preset { get; set; }

    /// <summary>CQ deste capítulo quando o codec está em Qualidade Constante (0 = usa o da config).</summary>
    [ObservableProperty]
    public partial int Cq { get; set; }

    /// <summary>Capítulo temporário: encodeia como parte, mas não vira capítulo no final.</summary>
    [ObservableProperty]
    public partial bool IsTemporary { get; set; }

    /// <summary>Média de bitrate REAL do vão do capítulo (janelas da curva de bitrate,
    /// ponderadas pelo vão) — o rótulo "· 5678 kbps" ao lado do nome na grade. Vazio
    /// enquanto o perfil de bitrate não carregou.</summary>
    [ObservableProperty]
    public partial string KbpsLabel { get; set; } = "";

    public Microsoft.UI.Xaml.Visibility KbpsVisibility =>
        string.IsNullOrEmpty(KbpsLabel)
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    partial void OnKbpsLabelChanged(string value) =>
        OnPropertyChanged(nameof(KbpsVisibility));

    /// <summary>Parte deste capítulo já existe na pasta de trabalho? E o tempo bate?
    /// Avaliado pela tela (probe das partes existentes, com cache por arquivo).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OkVisibility), nameof(MismatchVisibility), nameof(OkTooltip), nameof(MismatchTooltip))]
    public partial PartFileStatus FileStatus { get; set; } = PartFileStatus.None;

    public Microsoft.UI.Xaml.Visibility TemporaryVisibility =>
        IsTemporary ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility OkVisibility =>
        FileStatus == PartFileStatus.Ok ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility MismatchVisibility =>
        FileStatus == PartFileStatus.Mismatch ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string OkTooltip => AppServices.Localizer.T("episodes.partOkTooltip");

    public string MismatchTooltip => AppServices.Localizer.T("episodes.partMismatchTooltip");

    partial void OnIsTemporaryChanged(bool value) =>
        OnPropertyChanged(nameof(TemporaryVisibility));
}
