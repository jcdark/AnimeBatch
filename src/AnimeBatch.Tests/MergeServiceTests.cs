using AnimeBatch.Core.Services;

namespace AnimeBatch.Tests;

/// <summary>Capítulos do arquivo final: TRECHOS temporários viram conteúdo e nunca marcador —
/// e SÓ a continuação imediata do capítulo que o temp partiu é recomposta. Linhas REAIS
/// consecutivas de mesmo título (editadas pelo usuário) emitem CADA UMA: o S01E04 real tinha
/// 2× "Episode" + 8× "Novo capítulo" reais e saiu com 4 marcadores quando a emissão colapsava
/// por título (reclamação do dono: "não incluiu o capítulo 6, que não está como temp").</summary>
public class MergeServiceTests
{
    private static string[] Lines(string txt) =>
        txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (string, double, double, bool, bool) Part(string title, double start, double end, bool temp = false) =>
        (title, start, end, temp, temp); // IsCritical e IsTemporary juntos nos trechos temporários

    [Fact]
    public void BuildChaptersTxt_recompoe_só_a_continuacao_do_trecho_temporario()
    {
        var txt = MergeService.BuildChaptersTxt(
        [
            Part("Episode", 0, 120),
            Part("Trecho 1", 120, 130, temp: true), // temp no MEIO do Episode
            Part("Episode", 130, 240),              // continuação gerada — não reemite
            Part("Intro", 240, 300),
        ]);

        var lines = Lines(txt);
        Assert.Equal(4, lines.Length); // 2 capítulos × 2 linhas
        Assert.Contains("CHAPTER01=00:00:00.000", lines);
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02=00:04:00.000", lines);
        Assert.Contains("CHAPTER02NAME=Intro", lines);
        Assert.DoesNotContain("Trecho 1", txt);
    }

    [Fact]
    public void BuildChaptersTxt_linhas_reais_consecutivas_de_mesmo_titulo_emitem_cada()
    {
        // caso real do S01E04: temp 1 no Episode + um SEGUNDO Episode real + vários "Novo capítulo"
        var txt = MergeService.BuildChaptersTxt(
        [
            Part("Episode", 0, 120),
            Part("Trecho 1", 120, 130, temp: true),
            Part("Episode", 130, 240), // continuação do temp — não reemite
            Part("Episode", 240, 300), // capítulo REAL do usuário (o "capítulo 6")
            Part("Novo capítulo", 300, 360),
            Part("Novo capítulo", 360, 420),
            Part("Credits", 420, 480),
        ]);

        var lines = Lines(txt);
        // Episode@0, Episode@240, Novo@300, Novo@360, Credits@420 — as linhas reais NADA somem
        Assert.Equal(10, lines.Length);
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02=00:04:00.000", lines);
        Assert.Contains("CHAPTER02NAME=Episode", lines);
        Assert.Contains("CHAPTER03=00:05:00.000", lines);
        Assert.Contains("CHAPTER03NAME=Novo capítulo", lines);
        Assert.Contains("CHAPTER04=00:06:00.000", lines);
        Assert.Contains("CHAPTER04NAME=Novo capítulo", lines);
        Assert.Contains("CHAPTER05NAME=Credits", lines);
        Assert.DoesNotContain("Trecho 1", txt);
    }

    [Fact]
    public void BuildChaptersTxt_critical_real_nao_recompoe_os_vizinhos()
    {
        // capítulo Critical NÃO-temporário é conteúdo próprio: os dois Episode seguem marcadores distintos
        var txt = MergeService.BuildChaptersTxt(
        [
            ("Episode", 0, 120, false, false),
            ("Cena final", 120, 130, true, false), // Critical real (bitrate alto manual)
            ("Episode", 130, 240, false, false),
        ]);

        var lines = Lines(txt);
        Assert.Equal(4, lines.Length);
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02=00:02:10.000", lines);
        Assert.Contains("CHAPTER02NAME=Episode", lines);
        Assert.DoesNotContain("Cena final", txt);
    }

    [Fact]
    public void BuildChaptersTxt_mesmo_capitulo_partido_por_dois_trechos_recompoe_um_só()
    {
        var txt = MergeService.BuildChaptersTxt(
        [
            Part("Episode", 0, 120),
            Part("Trecho 1", 120, 130, temp: true),
            Part("Episode", 130, 240),
            Part("Trecho 2", 240, 250, temp: true),
            Part("Episode", 250, 360),
        ]);

        var lines = Lines(txt);
        Assert.Equal(2, lines.Length); // um único marcador Episode cobrindo as três metades
        Assert.Contains("CHAPTER01=00:00:00.000", lines);
        Assert.Contains("CHAPTER01NAME=Episode", lines);
    }

    [Fact]
    public void BuildChaptersTxt_titulo_diferente_apos_trecho_mantem_entrada()
    {
        var txt = MergeService.BuildChaptersTxt(
        [
            Part("Episode", 0, 120),
            Part("Trecho 1", 120, 130, temp: true),
            Part("Credits", 130, 240),
        ]);

        var lines = Lines(txt);
        Assert.Equal(4, lines.Length); // Episode + Credits, cada uma 1x
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02=00:02:10.000", lines);
        Assert.Contains("CHAPTER02NAME=Credits", lines);
    }

    [Fact]
    public void BuildFinalChaptersTxt_recompoe_só_a_continuacao_e_mantem_reais()
    {
        // snapshot real: temp no meio do Episode, depois uma linha REAL distinta
        var txt = MergeService.BuildFinalChaptersTxt(
        [
            new FinalChapter(1, "Episode", 0),
            new FinalChapter(2, "Trecho 1", 120, IsTemporary: true),
            new FinalChapter(3, "Episode", 150),  // continuação gerada — não reemite
            new FinalChapter(4, "Novo capítulo", 240),
            new FinalChapter(5, "Novo capítulo", 300),
        ]);

        var lines = Lines(txt);
        Assert.Equal(6, lines.Length); // Episode@0, Novo@240, Novo@300
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02NAME=Novo capítulo", lines);
        Assert.Contains("CHAPTER03NAME=Novo capítulo", lines);
        Assert.DoesNotContain("Trecho 1", txt);
    }

    [Fact]
    public void FinalChapter_json_round_trip_preserva_temporarios()
    {
        var json = MergeService.BuildFinalChaptersJson(
        [
            new FinalChapter(1, "Episode", 0),
            new FinalChapter(2, "Trecho 1", 120, IsTemporary: true),
        ]);

        var back = MergeService.ParseFinalChapters(json);

        Assert.NotNull(back);
        Assert.Equal(2, back!.Count);
        Assert.False(back[0].IsTemporary);
        Assert.True(back[1].IsTemporary);
        // snapshot antigo sem "tmp" carrega como não-temporário
        var legacy = MergeService.ParseFinalChapters("""[{"n":1,"t":"Episode","s":0}]""");
        Assert.NotNull(legacy);
        Assert.False(legacy![0].IsTemporary);
    }

    [Fact]
    public void BuildCumulativeChaptersTxt_recompoe_capitulo_partido_por_trecho()
    {
        var txt = MergeService.BuildCumulativeChaptersTxt(
        [
            ("Episode", 0, 120, false, false),
            ("Trecho 1", 120, 130, true, true),
            ("Episode", 130, 240, false, false),
            ("Ending", 240, 330, false, false),
        ]);

        var lines = Lines(txt);
        Assert.Equal(4, lines.Length);
        Assert.Contains("CHAPTER01=00:00:00.000", lines);
        Assert.Contains("CHAPTER01NAME=Episode", lines);
        Assert.Contains("CHAPTER02=00:04:00.000", lines); // posição cumulativa (240s)
        Assert.Contains("CHAPTER02NAME=Ending", lines);
    }

    [Fact]
    public void BuildCumulativeChaptersTxt_linha_real_seguinte_nao_e_engolida()
    {
        var txt = MergeService.BuildCumulativeChaptersTxt(
        [
            ("Episode", 0, 120, false, false),
            ("Trecho 1", 120, 130, true, true),
            ("Episode", 130, 240, false, false), // continuação — não reemite
            ("Episode", 240, 300, false, false), // linha REAL — emite
        ]);

        var lines = Lines(txt);
        Assert.Equal(4, lines.Length);
        Assert.Contains("CHAPTER02=00:04:00.000", lines);
        Assert.Contains("CHAPTER02NAME=Episode", lines);
    }
}
