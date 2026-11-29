using AnimeBatch.Core.Models;
using AnimeBatch.Core.Services;
using Xunit;

namespace AnimeBatch.Tests;

/// <summary>Capítulos ordenados (ChapterSegmentUID): parser do XML do mkvextract, guarda
/// de grade torta no BuildRanges, args de áudio por canalidade + CFR, capítulos cumulativos
/// do merge e — com tools\ presente — resolução REAL de links em mkvs sintéticos.</summary>
public class OrderedChaptersTests
{
    /// <summary>Estrutura real do mkvextract (WHW Bubblegum Crisis 2040): 4 capítulos, o
    /// Opening e o Ending apontando para segmentos externos, títulos em 2 idiomas.</summary>
    private const string XmlWhw = """"
        <?xml version="1.0"?>
        <!-- <!DOCTYPE Chapters SYSTEM "matroskachapters.dtd"> -->
        <Chapters>
          <EditionEntry>
            <EditionFlagDefault>1</EditionFlagDefault>
            <EditionFlagOrdered>1</EditionFlagOrdered>
            <ChapterAtom>
              <ChapterTimeStart>00:00:00.000000000</ChapterTimeStart>
              <ChapterTimeEnd>00:01:28.272000000</ChapterTimeEnd>
              <ChapterSegmentUID format="hex">91120cde723e28c195ae853ae347be0e</ChapterSegmentUID>
              <ChapterDisplay>
                <ChapterString>Opening - "Y'know" by Akira Sudou</ChapterString>
                <ChapterLanguage>eng</ChapterLanguage>
              </ChapterDisplay>
              <ChapterDisplay>
                <ChapterString>Opening  - "Y'know" de Akira Sudou</ChapterString>
                <ChapterLanguage>spa</ChapterLanguage>
              </ChapterDisplay>
            </ChapterAtom>
            <ChapterAtom>
              <ChapterTimeStart>00:00:00.000000000</ChapterTimeStart>
              <ChapterTimeEnd>00:21:05.856000000</ChapterTimeEnd>
              <ChapterDisplay>
                <ChapterString>Episode</ChapterString>
              </ChapterDisplay>
            </ChapterAtom>
            <ChapterAtom>
              <ChapterTimeStart>00:00:00.000000000</ChapterTimeStart>
              <ChapterTimeEnd>00:01:29.289000000</ChapterTimeEnd>
              <ChapterSegmentUID format="hex">a8bb0bbdca0ba87ab17fc3ee30cc34f2</ChapterSegmentUID>
              <ChapterDisplay>
                <ChapterString>Ending - "Waiting for You" by Akira Sudou</ChapterString>
              </ChapterDisplay>
            </ChapterAtom>
            <ChapterAtom>
              <ChapterTimeStart>00:21:05.920000000</ChapterTimeStart>
              <ChapterTimeEnd>00:21:36.575000000</ChapterTimeEnd>
              <ChapterDisplay>
                <ChapterString>Siguiente Episodio</ChapterString>
              </ChapterDisplay>
            </ChapterAtom>
          </EditionEntry>
        </Chapters>
        """";

    [Fact]
    public void ParseChaptersXml_extrai_tempos_uids_e_primeiro_idioma()
    {
        var atoms = OrderedChaptersService.ParseChaptersXml(XmlWhw);

        Assert.Equal(4, atoms.Count);
        Assert.Equal(88.272, atoms[0].End, 3);
        Assert.Equal("91120cde723e28c195ae853ae347be0e", atoms[0].SegmentUid);
        Assert.StartsWith("Opening", atoms[0].Title);
        Assert.Null(atoms[1].SegmentUid); // "Episode" vive no próprio episódio
        Assert.Equal("a8bb0bbdca0ba87ab17fc3ee30cc34f2", atoms[2].SegmentUid);
        Assert.Equal(1265.920, atoms[3].Start);
        Assert.Equal(30.655, atoms[3].Duration, 3);
    }

    [Fact]
    public void ParseChaptersXml_xml_sem_capitulos_ou_invalido_da_lista_vazia()
    {
        Assert.Empty(OrderedChaptersService.ParseChaptersXml("<not-xml"));
        Assert.Empty(OrderedChaptersService.ParseChaptersXml("<Chapters></Chapters>"));
    }

    [Theory]
    [InlineData("00:00:00.000000000", 0.0)]
    [InlineData("00:21:05.920000000", 1265.92)]
    [InlineData("01:00:00.500000000", 3600.5)]
    [InlineData(null, null)]
    [InlineData("lixo", null)]
    public void ParseTimestamp_lida_com_formatos_do_matroska(string? value, double? expected)
    {
        Assert.Equal(expected, OrderedChaptersService.ParseTimestamp(value));
    }

    [Fact]
    public async Task ResolveAsync_sem_mkvextract_devolve_null_sem_estourar()
    {
        var svc = new OrderedChaptersService("inexistente-mkvextract.exe", "inexistente-mkvmerge.exe");
        var result = await svc.ResolveAsync("qualquer.mkv");
        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveAsync_episodio_sem_links_nao_monta_plano()
    {
        Skip.IfNot(IntegrationHelpers.HasFfmpeg && IntegrationHelpers.Tools.MkvExtractPath is not null,
            "tools\\ sem mkvextract — rode scripts/setup-tools.ps1");
        var tools = IntegrationHelpers.Tools;
        var svc = new OrderedChaptersService(tools.MkvExtractPath!, tools.MkvMergePath!);

        var plain = Path.Combine(Path.GetTempPath(), $"ob-plain-{Guid.NewGuid():N}.mkv");
        try
        {
            await EncodeTinyMkvAsync(tools.FfmpegPath!, plain);
            Assert.Null(await svc.ResolveAsync(plain));
        }
        finally
        {
            File.Delete(plain);
        }
    }

    [Fact]
    public async Task ResolveAsync_encontra_arquivo_linkado_na_pasta()
    {
        Skip.IfNot(IntegrationHelpers.HasFfmpeg && IntegrationHelpers.Tools.MkvExtractPath is not null,
            "tools\\ sem mkvextract — rode scripts/setup-tools.ps1");
        var tools = IntegrationHelpers.Tools;
        var svc = new OrderedChaptersService(tools.MkvExtractPath!, tools.MkvMergePath!);

        var dir = Path.Combine(Path.GetTempPath(), $"ob-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var episode = Path.Combine(dir, "ep.mkv");
            var ncop = Path.Combine(dir, "CLOP.mkv");
            var plain = Path.Combine(dir, "plain.mkv");
            await EncodeTinyMkvAsync(tools.FfmpegPath!, plain);
            await EncodeTinyMkvAsync(tools.FfmpegPath!, ncop);

            // segment_uid REAL do linkado (o mesmo fluxo que o resolvedor usa na pasta)
            var (json, ok) = ProcessRunner.Capture(tools.MkvMergePath!, ["-J", ncop], 20_000);
            Assert.True(ok);
            var uid = System.Text.Json.JsonDocument.Parse(json)
                .RootElement.GetProperty("container").GetProperty("properties")
                .GetProperty("segment_uid").GetString();
            Assert.NotNull(uid);

            var chaptersXml = Path.Combine(dir, "chapters.xml");
            await File.WriteAllTextAsync(chaptersXml, $"""
                <?xml version="1.0"?>
                <Chapters>
                  <EditionEntry>
                    <EditionFlagOrdered>1</EditionFlagOrdered>
                    <ChapterAtom>
                      <ChapterTimeStart>00:00:00.000000000</ChapterTimeStart>
                      <ChapterTimeEnd>00:00:01.000000000</ChapterTimeEnd>
                      <ChapterSegmentUID format="hex">{uid}</ChapterSegmentUID>
                      <ChapterDisplay><ChapterString>Opening</ChapterString></ChapterDisplay>
                    </ChapterAtom>
                    <ChapterAtom>
                      <ChapterTimeStart>00:00:00.000000000</ChapterTimeStart>
                      <ChapterTimeEnd>00:00:01.000000000</ChapterTimeEnd>
                      <ChapterDisplay><ChapterString>Episode</ChapterString></ChapterDisplay>
                    </ChapterAtom>
                  </EditionEntry>
                </Chapters>
                """);

            // remuxa o episódio com a edição ordenada (mkvmerge troca os capítulos;
            // saída em arquivo NOVO — mkvmerge recusa saída sobre o próprio input)
            var (muxOut, muxOk) = ProcessRunner.Capture(tools.MkvMergePath!,
                ["-o", episode, "--chapters", chaptersXml, plain], 60_000);
            Assert.True(muxOk, muxOut);

            var resolved = await svc.ResolveAsync(episode);
            Assert.NotNull(resolved);
            Assert.False(resolved.Failed);
            Assert.Equal(2, resolved.Parts.Count);
            Assert.Equal(ncop, resolved.Parts[0].SourcePath); // opening corta do linkado
            Assert.Null(resolved.Parts[1].SourcePath);        // episódio corta de si mesmo
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task EncodeTinyMkvAsync(string ffmpeg, string outputPath)
    {
        var (_, ok) = ProcessRunner.Capture(ffmpeg,
        [
            "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=1:size=128x96:rate=10",
            "-f", "lavfi", "-i", "sine=duration=1", "-c:v", "libx264", "-preset", "ultrafast",
            "-c:a", "aac", "-shortest", "-y", outputPath,
        ], 60_000);
        Assert.True(ok, "ffmpeg não gerou o mkv de teste");
        await Task.CompletedTask;
    }

    // ---- guarda de grade torta no BuildRanges ----

    [Fact]
    public void BuildRanges_inicios_duplicados_vira_capitulo_unico()
    {
        // assinatura da sonda achatada de edição ordenada: Opening/Episódio/Ending em 0
        var chapters = new List<ChapterInfo>
        {
            new(1, "Opening - X", 0, 88.272),
            new(2, "Episodio", 0, 1265.856),
            new(3, "Ending - Y", 0, 89.289),
            new(4, "Siguiente", 1265.92, 1296.575),
        };
        var svc = new ChapterService();
        var ranges = svc.BuildRanges(chapters, 1296.575);

        var single = Assert.Single(ranges);
        Assert.Equal(0, single.StartSeconds);
        Assert.Equal(1296.575, single.EndSeconds);
    }

    [Fact]
    public void BuildRanges_capitulos_normais_seguem_o_fluxo_antigo()
    {
        var chapters = new List<ChapterInfo>
        {
            new(1, "Abertura", 0, 90),
            new(2, "Historia", 90, 1200),
            new(3, "Encerramento", 1200, 1290),
        };
        var svc = new ChapterService();
        var ranges = svc.BuildRanges(chapters, 1296.575);

        Assert.Equal(3, ranges.Count);
        Assert.Equal(0, ranges[0].StartSeconds);
        Assert.Equal(89.999, ranges[0].EndSeconds, 3);
        Assert.Equal(1296.575, ranges[^1].EndSeconds);
    }

    // ---- args: áudio por canalidade + CFR ----

    [Theory]
    [InlineData(1, 64)]
    [InlineData(2, 128)]
    [InlineData(6, 240)]
    [InlineData(8, 240)]
    public void AudioBitrateFor_segue_a_regra_do_dono(int channels, int kbps) =>
        Assert.Equal(kbps, EncodeService.AudioBitrateFor(channels));

    private static string JoinEncodeArgs(EncodeService.JobItemRef item) =>
        string.Join(' ', EncodeService.BuildArgs(
            "src.mkv", item, "out.mkv",
            ["-c:v", "av1_nvenc", "-preset", "p1"], "pass", 0, null, 10));

    [Fact]
    public void BuildArgs_com_canalidades_mapeia_todas_as_faixas_com_bitrate_proprio()
    {
        var item = new EncodeService.JobItemRef(0, 10, 500, AudioChannels: [2, 1, 6]);
        var line = JoinEncodeArgs(item);

        Assert.Contains("-map 0:a", line);
        Assert.Contains("-b:a:0 128k", line);
        Assert.Contains("-b:a:1 64k", line);
        Assert.Contains("-b:a:2 240k", line);
        Assert.DoesNotContain("-map 0:a:0?", line); // map cumulativo — nunca os dois
        Assert.DoesNotContain("160k", line);
    }

    [Fact]
    public void BuildArgs_sem_canalidades_mantem_comportamento_antigo()
    {
        var line = JoinEncodeArgs(new EncodeService.JobItemRef(0, 10, 500));
        Assert.Contains("-map 0:a:0?", line);
        Assert.Contains("-b:a 160k", line);
        Assert.DoesNotContain("-map 0:a ", line);
    }

    [Fact]
    public void BuildArgs_com_fps_ratio_normaliza_para_cfr()
    {
        var line = JoinEncodeArgs(new EncodeService.JobItemRef(0, 10, 500, FpsRatio: "24000/1001"));
        Assert.Contains("-fps_mode cfr", line);
        Assert.Contains("-r 24000/1001", line);

        var sem = JoinEncodeArgs(new EncodeService.JobItemRef(0, 10, 500));
        Assert.DoesNotContain("-fps_mode", sem);
    }

    [Fact]
    public void BuildHandBrakeArgs_com_canalidades_e_fps_lista_todas_as_faixas()
    {
        var cfg = new CodecEncodeConfig { Code = "nvenc_av1", Preset = 1 };
        var (args, _) = EncodeService.BuildHandBrakeArgs(
            cfg, 500, "src.mkv",
            new EncodeService.JobItemRef(0, 10, 500, AudioChannels: [2, 6], FpsRatio: "24000/1001"),
            "out.mkv");

        var line = string.Join(' ', args);
        Assert.Contains("--audio 1,2", line);
        Assert.Contains("--ab 128,240", line);
        // o decimal chega ao HB com precisão suficiente para ele quantizar em 24000/1001
        Assert.Contains("--rate 23.9760239760", line);
        Assert.DoesNotContain("160", line);
    }

    // ---- capítulos cumulativos do merge ----

    [Fact]
    public void BuildSubtitlePassArgs_todos_os_inputs_antes_de_qualquer_map()
    {
        var args = EncodeService.BuildSubtitlePassArgs("final.mkv", "out.mkv",
            [("origem.mkv", 0.0), ("cled.mkv", 12.5)]);

        var line = string.Join(' ', args);
        // TODOS os -i vêm antes do PRIMEIRO -map: -map é opção de SAÍDA — antes de um -i o
        // ffmpeg morre ("Option map cannot be applied to input url …"; bug real de 29/11
        // deixou 5 finais sem legendas, visto no crash.log)
        var ultimoInput = line.LastIndexOf("-i ");
        var primeiroMap = line.IndexOf("-map", StringComparison.Ordinal);
        Assert.True(ultimoInput != -1 && primeiroMap != -1 && ultimoInput < primeiroMap,
            $"-map apareceu antes do último -i: {line}");
        Assert.Contains("-i final.mkv -itsoffset 0 -i origem.mkv -itsoffset 12.5 -i cled.mkv", line);
        Assert.Contains("-map 0 -map 1:s? -map 1:t? -map 2:s? -map 2:t? -c copy out.mkv", line);
        Assert.DoesNotContain("-ss", line); // sem corte: a legenda entra INTEIRA da origem
    }

    [Fact]
    public void BuildCumulativeChaptersTxt_soma_duracoes_e_pula_temporarios()
    {
        var txt = MergeService.BuildCumulativeChaptersTxt(
        [
            ("Opening", 0, 88.272, false, false),
            ("Episodio", 0, 1265.856, false, false),
            ("Ending", 0, 89.289, false, false),
            ("Preview (temporário)", 1265.92, 1296.575, true, true),
        ]);

        var lines = txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(6, lines.Length); // 3 capítulos × 2 linhas — o temporário não entra
        Assert.Contains("CHAPTER01=00:00:00.000", lines);
        Assert.Contains("CHAPTER02=00:01:28.272", lines);
        Assert.Contains("CHAPTER03=00:22:34.128", lines);
        Assert.DoesNotContain("Preview", txt);
    }
}
