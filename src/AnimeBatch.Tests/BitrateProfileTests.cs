using AnimeBatch.Core.Services;

namespace AnimeBatch.Tests;

public class BitrateProfileTests
{
    [Fact]
    public void ParsePackets_le_csv_do_ffprobe()
    {
        var csv = "0.000000,13624\n0.042000,3334\n0.250000,5995\nN/A,100\nlinha ruim\n\n";
        var packets = BitrateProfileService.ParsePackets(csv);

        Assert.Equal(3, packets.Length);
        Assert.Equal(0.0, packets[0].PtsSeconds, 6);
        Assert.Equal(13624, packets[0].Bytes);
        Assert.Equal(0.25, packets[2].PtsSeconds, 6);
    }

    [Fact]
    public void Aggregate_soma_bytes_por_janela_e_converte_em_kbps()
    {
        // 50 pacotes de 10.000 bytes a cada 0,2s = 50.000 bytes/s; 25 por janela de 5s
        // = 250.000 bytes → 2.000.000 bits / 5 s / 1000 = 400 kbps
        var packets = Enumerable.Range(0, 50)
            .Select(i => new VideoPacket(i * 0.2, 10_000))
            .ToArray();

        var windows = BitrateProfileService.Aggregate(packets, durationSeconds: 10);

        Assert.Equal(2, windows.Count);
        Assert.All(windows, w => Assert.Equal(400, w.Kbps, 3));
        Assert.Equal(0, windows[0].Start, 3);
        Assert.Equal(5, windows[0].End, 3);
        Assert.Equal(10, windows[1].End, 3);
    }

    [Fact]
    public void Aggregate_ultima_janela_parcial_nao_subestima()
    {
        // 400 kbps constantes; duração 7s → última janela tem vão de 2s
        // (35 pacotes = 7s exatos; pacote ALEM da duração tem teste à parte)
        var packets = Enumerable.Range(0, 35)
            .Select(i => new VideoPacket(i * 0.2, 10_000)) // 50.000 bytes por segundo
            .ToArray();

        var windows = BitrateProfileService.Aggregate(packets, durationSeconds: 7);

        Assert.Equal(2, windows.Count);
        Assert.Equal(400, windows[1].Kbps, 1); // bytes em 2s, não em 5s
        Assert.Equal(7, windows[1].End, 3);
    }

    [Fact]
    public void Aggregate_descarta_pts_negativo_e_bytes_nulo()
    {
        var packets = new VideoPacket[]
        {
            new(-1.5, 5000),        // pts negativo (b-frame sem ordem de apresentação)
            new(1.0, 0),            // pacote vazio
            new(1.0, 4000),
        };

        var windows = BitrateProfileService.Aggregate(packets, durationSeconds: 5);

        Assert.Single(windows);
        Assert.Equal(4000 * 8 / 5.0 / 1000.0, windows[0].Kbps, 3);
    }

    [Fact]
    public void Aggregate_pacote_alem_da_duracao_cai_na_ultima_janela()
    {
        var packets = new VideoPacket[]
        {
            new(0.0, 1000),
            new(9.99, 1000), // além da última borda cheia
        };

        var windows = BitrateProfileService.Aggregate(packets, durationSeconds: 10);

        Assert.Equal(2, windows.Count);
        Assert.Equal(1000 * 8 / 5.0 / 1000.0, windows[0].Kbps, 3);
        Assert.Equal(1000 * 8 / 5.0 / 1000.0, windows[1].Kbps, 3);
    }

    [Fact]
    public void Aggregate_entrada_vazia_ou_duracao_invalida_nao_quebra()
    {
        Assert.Empty(BitrateProfileService.Aggregate([], 0));
        Assert.Empty(BitrateProfileService.Aggregate([], -5));
        Assert.Empty(BitrateProfileService.Aggregate([new VideoPacket(1, 100)], 0));
    }

    [Fact]
    public void Profile_estatisticas_min_media_pico_das_janelas()
    {
        var profile = new BitrateProfile(15, 5,
            [new BitrateWindow(0, 5, 300), new BitrateWindow(5, 10, 900), new BitrateWindow(10, 15, 600)]);

        Assert.Equal(300, profile.MinKbps, 3);
        Assert.Equal(600, profile.AverageKbps, 3);
        Assert.Equal(900, profile.MaxKbps, 3);
        Assert.Equal(0, new BitrateProfile(0, 5, []).MinKbps);
    }

    [Fact]
    public void AggregateBands_um_bloco_por_minuto_com_media_ponderada()
    {
        // 3 min: dois com janelas de 400 kbps e um com 1200; janelas de 5s alinhadas
        var windows = new List<BitrateWindow>();
        for (var i = 0; i < 36; i++)
            windows.Add(new BitrateWindow(i * 5, (i + 1) * 5, i < 24 ? 400 : 1200));
        var profile = new BitrateProfile(180, 5, windows);

        var bands = BitrateProfileService.AggregateBands(profile);

        Assert.Equal(3, bands.Count);
        Assert.Equal(400, bands[0].Kbps, 3);
        Assert.Equal(400, bands[1].Kbps, 3);
        Assert.Equal(1200, bands[2].Kbps, 3);
        Assert.Equal(0, bands[0].Start, 3);
        Assert.Equal(60, bands[1].Start, 3); // bloco i começa em i*60 — minuto 1 = [60,120)
        Assert.Equal(180, bands[2].End, 3);
    }

    [Fact]
    public void AggregateBands_janela_parcial_pesa_o_vao_real_e_corta_na_duracao()
    {
        // 62,5s: minuto 0 cheio (12 janelas de 400), minuto 1 só com a janela parcial de 800
        var windows = new List<BitrateWindow>();
        for (var i = 0; i < 12; i++)
            windows.Add(new BitrateWindow(i * 5, (i + 1) * 5, 400));
        windows.Add(new BitrateWindow(60, 62.5, 800));
        var profile = new BitrateProfile(62.5, 5, windows);

        var bands = BitrateProfileService.AggregateBands(profile);

        Assert.Equal(2, bands.Count);
        Assert.Equal(400, bands[0].Kbps, 3);
        Assert.Equal(800, bands[1].Kbps, 3); // única janela do bloco: peso é o próprio valor
        Assert.Equal(62.5, bands[1].End, 3);
    }

    [Fact]
    public void AggregateBands_passo_do_zoom_agrupa_duas_janelas_por_bloco_alinhado_ao_tempo()
    {
        // 30 s alternando 400/1200 a cada 10 s: no passo de 10 s cada bloco soma as suas
        // 2 janelas — e os blocos nascem em múltiplos de 10 (colados na curva no pan)
        var windows = new List<BitrateWindow>();
        for (var i = 0; i < 6; i++)
            windows.Add(new BitrateWindow(i * 5, (i + 1) * 5, i / 2 % 2 == 0 ? 400 : 1200));
        var profile = new BitrateProfile(30, 5, windows);

        var bands = BitrateProfileService.AggregateBands(profile, 10);

        Assert.Equal(3, bands.Count);
        Assert.Equal(400, bands[0].Kbps, 3);
        Assert.Equal(1200, bands[1].Kbps, 3);
        Assert.Equal(400, bands[2].Kbps, 3);
        Assert.Equal(0, bands[0].Start, 3);
        Assert.Equal(10, bands[1].Start, 3);
        Assert.Equal(20, bands[2].Start, 3);
        Assert.Equal(30, bands[2].End, 3);
    }

    [Fact]
    public void AggregateBands_passo_da_janela_da_curva_e_um_bloco_por_janela()
    {
        // zoom máximo: o passo é a própria janela de 5 s — a barra tem a resolução da curva
        var profile = new BitrateProfile(15, 5,
            [new BitrateWindow(0, 5, 300), new BitrateWindow(5, 10, 900), new BitrateWindow(10, 15, 600)]);

        var bands = BitrateProfileService.AggregateBands(profile, BitrateProfileService.WindowSeconds);

        Assert.Equal(3, bands.Count);
        Assert.Equal([300, 900, 600], bands.Select(b => b.Kbps).ToArray());
        Assert.Equal([0, 5, 10], bands.Select(b => b.Start).ToArray());
    }

    [Fact]
    public void BandSecondsFor_episodio_inteiro_e_um_minuto_e_afina_com_o_zoom()
    {
        // episódio de 24 min num plot de 590 px: o bloco de 1 min tem ~24 px → fica 1 min
        Assert.Equal(60, BitrateProfileService.BandSecondsFor(1474, 590));
        // zoom num plot de 590 px: o minuto passa dos 120 px e o passo desce até caber
        Assert.Equal(30, BitrateProfileService.BandSecondsFor(180, 590)); // 60s = 197px > 120; 30s = 98px
        Assert.Equal(20, BitrateProfileService.BandSecondsFor(120, 590)); // 30s = 147px > 120; 20s = 98px
        Assert.Equal(10, BitrateProfileService.BandSecondsFor(60, 590));  // 15s = 147px > 120; 10s = 98px
    }

    [Fact]
    public void BandSecondsFor_vao_minimo_fica_na_janela_da_curva()
    {
        // vão mínimo do zoom (20 s): nenhum passo cabe em 120 px (5 s = 147 px) → o mais fino
        Assert.Equal(BitrateProfileService.WindowSeconds, BitrateProfileService.BandSecondsFor(20, 590));
        Assert.Equal(BitrateProfileService.WindowSeconds, BitrateProfileService.BandSecondsFor(20, 5000));
        // mesma janela num plot estreito: 5 s cabe → continua o passo mais fino
        Assert.Equal(BitrateProfileService.WindowSeconds, BitrateProfileService.BandSecondsFor(20, 400));
    }

    [Fact]
    public void BandSecondsFor_limite_e_a_janela_em_que_o_bloco_atinge_o_teto_de_pixels()
    {
        // plot de 590 px: 1 min atinge 120 px com a janela em ~295 s (60/295*590 = 120)
        Assert.Equal(60, BitrateProfileService.BandSecondsFor(296, 590)); // 1 min = 119,6px
        Assert.Equal(30, BitrateProfileService.BandSecondsFor(294, 590)); // 1 min = 120,4px
        // janela/geometria inválidas (painel sem medida) não dão passo inválido
        Assert.Equal(60, BitrateProfileService.BandSecondsFor(0, 590));
        Assert.Equal(60, BitrateProfileService.BandSecondsFor(100, 0));
        Assert.Equal(60, BitrateProfileService.BandSecondsFor(100, 590, 0));
    }

    [Fact]
    public void ClassifyBand_corta_na_media_e_no_meio_do_vanco_ate_o_pico()
    {
        // régua: média 500, pico 1500 → corte amarelo/vermelho em (500+1500)/2 = 1000
        Assert.Equal(BitrateBandLevel.Low, BitrateProfileService.ClassifyBand(500, 500, 1500));
        Assert.Equal(BitrateBandLevel.Low, BitrateProfileService.ClassifyBand(499, 500, 1500));
        Assert.Equal(BitrateBandLevel.Mid, BitrateProfileService.ClassifyBand(501, 500, 1500));
        Assert.Equal(BitrateBandLevel.Mid, BitrateProfileService.ClassifyBand(1000, 500, 1500));
        Assert.Equal(BitrateBandLevel.High, BitrateProfileService.ClassifyBand(1001, 500, 1500));
        Assert.Equal(BitrateBandLevel.Low, BitrateProfileService.ClassifyBand(0, 0, 0));
    }

    [Fact]
    public void SerializeDeserialize_round_trip_preserva_pacotes()
    {
        var packets = new VideoPacket[]
        {
            new(0.0, 13624),
            new(0.042, 3334),
            new(120.5, 99),
        };
        const string path = @"E:\x\ep.mkv";

        var text = BitrateProfileService.SerializePackets(path, length: 12345, mtimeUtcTicks: 67890, packets);
        var back = BitrateProfileService.DeserializePackets(text, path, length: 12345, mtimeUtcTicks: 67890);

        Assert.NotNull(back);
        Assert.Equal(packets.Length, back!.Length);
        for (var i = 0; i < packets.Length; i++)
        {
            Assert.Equal(packets[i].PtsSeconds, back[i].PtsSeconds, 6);
            Assert.Equal(packets[i].Bytes, back[i].Bytes);
        }
    }

    [Fact]
    public void Deserialize_cache_obsoleto_por_tamanho_ou_mtime_devolve_null()
    {
        var packets = new[] { new VideoPacket(1.0, 1000) };
        const string path = @"E:\x\ep.mkv";
        var text = BitrateProfileService.SerializePackets(path, 12345, 67890, packets);

        Assert.Null(BitrateProfileService.DeserializePackets(text, path, 99999, 67890)); // tamanho mudou
        Assert.Null(BitrateProfileService.DeserializePackets(text, path, 12345, 11111)); // mtime mudou
        Assert.Null(BitrateProfileService.DeserializePackets(text, @"E:\x\outro.mkv", 12345, 67890)); // outro arquivo
        Assert.Null(BitrateProfileService.DeserializePackets("lixo sem header", path, 12345, 67890));
        Assert.Null(BitrateProfileService.DeserializePackets("v2|cabeçalho|desconhecido|1\n", path, 12345, 67890));
    }

    [Fact]
    public void CachePathFor_segue_o_padrao_stem_hash8_do_store()
    {
        const string source = @"E:\Animes\[WHW] Ep 01.mkv";
        var path = BitrateProfileService.CachePathFor(@"C:\cache", source);

        Assert.StartsWith(@"C:\cache", path);
        Assert.EndsWith(".packets", path, StringComparison.Ordinal);
        // mesma semente do ChapterEditsStore (stem sanitizado + 8 hex do caminho), extensão nova
        var storeName = new ChapterEditsStore().PathFor(source);
        Assert.Equal(Path.GetFileNameWithoutExtension(storeName) + ".packets", Path.GetFileName(path));
    }

    // ---- corridas por cor (divisão automática de temporários) ----

    /// <summary>Perfil sintético com kbps CONSTANTES por minuto (janelas de 5 s alinhadas,
    /// minutos encadeados no tempo) — cada bloco de AggregateBands herda o valor do minuto.</summary>
    private static BitrateProfile ProfilePorMinuto(params (double Duration, double Kbps)[] minutos)
    {
        var windows = new List<BitrateWindow>();
        var offset = 0.0;
        foreach (var (duration, kbps) in minutos)
        {
            for (var t = 0.0; t < duration; t += 5)
                windows.Add(new BitrateWindow(offset + t, offset + Math.Min(t + 5, duration), kbps));
            offset += duration;
        }
        var total = minutos.Sum(m => m.Duration);
        return new BitrateProfile(total, 5, windows);
    }

    [Fact]
    public void GroupRunsByLevel_exemplo_do_dono_verde_verde_amarelo_vermelho_amarelo_amarelo()
    {
        // 6 blocos de 1 min: médias 100/100/300/500/300/300 → média global das janelas
        // 266,67, pico 500, corte amarelo/vermelho em 383,33
        // → V V A Vm A A = 4 corridas (exemplo do pedido do dono)
        var profile = ProfilePorMinuto((60, 100), (60, 100), (60, 300), (60, 500), (60, 300), (60, 300));

        var runs = BitrateProfileService.GroupRunsByLevel(profile);

        Assert.Equal(4, runs.Count);
        Assert.Equal(0, runs[0].Start, 3);
        Assert.Equal(120, runs[0].End, 3); // os dois verdes viram UMA corrida
        Assert.Equal(BitrateBandLevel.Low, runs[0].Level);
        Assert.Equal(100, runs[0].Kbps, 3);
        Assert.Equal((120, 180, BitrateBandLevel.Mid), (runs[1].Start, runs[1].End, runs[1].Level));
        Assert.Equal((180, 240, BitrateBandLevel.High), (runs[2].Start, runs[2].End, runs[2].Level));
        Assert.Equal((240, 360, BitrateBandLevel.Mid), (runs[3].Start, runs[3].End, runs[3].Level));
    }

    [Fact]
    public void GroupRunsByLevel_minutos_verdes_consecutivos_re_ponderam_a_media_e_bloco_parcial()
    {
        // min 0 = 100, min 1 = 200 (ambos VERDES: média global 257,14), depois 90s de 400
        // (vermelho: corte amarelo/vermelho em 328,57) → 2 corridas; a verde re-pondera
        // (100×60 + 200×60)/120 = 150 e a vermelha cobre o último bloco PARCIAL [120,210)
        var profile = ProfilePorMinuto((60, 100), (60, 200), (90, 400));

        var runs = BitrateProfileService.GroupRunsByLevel(profile);

        Assert.Equal(2, runs.Count);
        Assert.Equal((0, 120, BitrateBandLevel.Low), (runs[0].Start, runs[0].End, runs[0].Level));
        Assert.Equal(150, runs[0].Kbps, 3);
        Assert.Equal((120, 210, BitrateBandLevel.High), (runs[1].Start, runs[1].End, runs[1].Level));
        Assert.Equal(400, runs[1].Kbps, 3);
    }

    [Fact]
    public void GroupRunsByLevel_cor_mudando_todo_minuto_vira_uma_corrida_por_bloco()
    {
        // minutos 100/400/600: média 366,67, pico 600, corte amarelo/vermelho em 483,33
        // → 100 Low (≤ média), 400 Mid (entre média e corte), 600 High — 1 corrida por bloco
        var profile = ProfilePorMinuto((60, 100), (60, 400), (60, 600));

        var runs = BitrateProfileService.GroupRunsByLevel(profile);

        Assert.Equal(3, runs.Count);
        Assert.Equal([0, 60, 120], runs.Select(r => r.Start).ToArray());
        Assert.Equal([60, 120, 180], runs.Select(r => r.End).ToArray());
        Assert.Equal([BitrateBandLevel.Low, BitrateBandLevel.Mid, BitrateBandLevel.High],
            runs.Select(r => r.Level).ToArray());
        Assert.Equal([100, 400, 600], runs.Select(r => r.Kbps).ToArray());
    }

    [Fact]
    public void GroupRunsByLevel_perfil_vazio_ou_invalido_da_lista_vazia()
    {
        Assert.Empty(BitrateProfileService.GroupRunsByLevel(new BitrateProfile(0, 5, [])));
        Assert.Empty(BitrateProfileService.GroupRunsByLevel(ProfilePorMinuto((60, 300)), blockSeconds: 0));
    }
}
