using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AnimeBatch.Core.Data;

namespace AnimeBatch.Core.Services;

/// <summary>Um ponto da curva de bitrate: janela de tempo na linha do tempo (VIRTUAL nos
/// capítulos ordenados) com a média de kbps de vídeo gasta nela.</summary>
public record BitrateWindow(double Start, double End, double Kbps);

/// <summary>Curva de bitrate de um vídeo: janelas fixas + duração considerada. Mín/média/pico
/// são derivados das janelas (o cabeçalho do gráfico mostra os três e a barra colorida usa
/// a mesma régua).</summary>
public record BitrateProfile(
    double DurationSeconds,
    double WindowSeconds,
    IReadOnlyList<BitrateWindow> Windows)
{
    public double MinKbps => Windows.Count == 0 ? 0 : Windows.Min(w => w.Kbps);
    public double AverageKbps => Windows.Count == 0 ? 0 : Windows.Average(w => w.Kbps);
    public double MaxKbps => Windows.Count == 0 ? 0 : Windows.Max(w => w.Kbps);
}

/// <summary>Ocupação de um bloco na barra colorida sob o gráfico: verde = trecho leve
/// (até a média do episódio), amarelo = intermediário, vermelho = perto do pico.</summary>
public enum BitrateBandLevel
{
    Low,
    Mid,
    High,
}

/// <summary>Corrida de blocos consecutivos de MESMA cor na barra colorida: início/fim no
/// tempo, a cor (nível) e a média de kbps ponderada pelo vão de toda a corrida. É a matéria
/// da divisão automática de capítulos temporários por cor — cada corrida vira um capítulo.</summary>
public sealed record BitrateRun(double Start, double End, BitrateBandLevel Level, double Kbps);

/// <summary>Um pacote de vídeo do container: instante (pts, em segundos) e tamanho em bytes.
/// É a menor unidade de gasto de bits — a curva é só uma soma desses por janela.</summary>
public readonly record struct VideoPacket(double PtsSeconds, long Bytes);

/// <summary>
/// Perfil de bitrate por tempo: lê o TAMANHO de cada pacote de vídeo direto do container
/// (ffprobe -show_entries packet — sem decodificar frame nenhum: ~2 s num episódio de
/// 24 min) e agrega em janelas de <see cref="WindowSeconds"/> segundos. É a matéria-prima
/// do gráfico da tela de Episódios: o usuário vê onde o vídeo gasta bits e marca capítulos
/// temporários nos picos. O agrupamento é por pts_time do pacote — imune a VFR e a
/// cabeçalho de fps mentiroso (Lições V0.66). Pacotes são cacheados em disco
/// (bitrate-profiles\) por caminho+tamanho+mtime: a segunda abertura é instantânea.
/// </summary>
public class BitrateProfileService(string ffprobePath, string? cacheDir = null)
{
    /// <summary>Tamanho da janela da curva em segundos (mesmo passo da Calibragem Automática;
    /// menor que isso vira ruído de cena, maior perde o detalhe que o usuário quer ver).</summary>
    public const double WindowSeconds = 5.0;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(120);

    private readonly string _ffprobePath = ffprobePath;
    private readonly string? _cacheDir = cacheDir ?? AppDataPaths.BitrateProfilesDir;

    /// <summary>Cache em memória por processo (caminho completo → pacotes): a curva é
    /// reconstruída a cada re-render/troca de seleção sem tocar disco nem ffprobe de novo.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VideoPacket[]> Memory = new();

    /// <summary>Pacotes de vídeo de um arquivo: ffprobe na primeira vez, cache depois.
    /// Falha de ffprobe propaga (arquivo ilegível); falha de CACHE nunca derruba (refaz).</summary>
    public async Task<VideoPacket[]> GetPacketsAsync(string videoPath, CancellationToken ct = default)
    {
        var key = Path.GetFullPath(videoPath);
        if (Memory.TryGetValue(key, out var cached))
            return cached;

        var fi = new FileInfo(key);
        if (fi.Exists && _cacheDir is not null)
        {
            try
            {
                var cacheFile = CachePathFor(_cacheDir, key);
                if (File.Exists(cacheFile))
                {
                    var fromDisk = DeserializePackets(
                        await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false),
                        key, fi.Length, fi.LastWriteTimeUtc.Ticks);
                    if (fromDisk is not null)
                    {
                        Memory[key] = fromDisk;
                        return fromDisk;
                    }
                }
            }
            catch
            {
                // cache corrompido/ilegível = simplesmente refaz com ffprobe
            }
        }

        var csv = await RunFfprobeAsync(key, ct).ConfigureAwait(false);
        var packets = ParsePackets(csv);
        Memory[key] = packets;

        if (fi.Exists && _cacheDir is not null)
        {
            try
            {
                Directory.CreateDirectory(_cacheDir);
                await File.WriteAllTextAsync(
                    CachePathFor(_cacheDir, key),
                    SerializePackets(key, fi.Length, fi.LastWriteTimeUtc.Ticks, packets),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                // sem cache em disco o serviço segue funcionando (só mais lento na 2ª vez)
            }
        }

        return packets;
    }

    /// <summary>Limpa caches (memória + disco) — para "limpar base de dados" e testes.</summary>
    public void ClearCache()
    {
        Memory.Clear();
        if (_cacheDir is null || !Directory.Exists(_cacheDir))
            return;
        foreach (var f in Directory.GetFiles(_cacheDir, "*.packets"))
        {
            try { File.Delete(f); } catch { /* arquivo travado: fica pra próxima */ }
        }
    }

    private async Task<string> RunFfprobeAsync(string videoPath, CancellationToken ct)
    {
        var args = new[]
        {
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "packet=pts_time,size",
            "-of", "csv=p=0",
            videoPath,
        };

        using var proc = ProcessRunner.Start(_ffprobePath, args,
            configure: psi => psi.StandardOutputEncoding = Encoding.UTF8);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ProbeTimeout);
        try
        {
            var stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.StandardError.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"ffprobe falhou (código {proc.ExitCode}) lendo pacotes de {videoPath}");
            return stdout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // estourou o timeout (o token do chamador segue vivo) — mata o ffprobe travado
            ProcessRunner.TryKill(proc);
            throw new InvalidOperationException(
                $"ffprobe não respondeu em {ProbeTimeout.TotalSeconds:0}s lendo pacotes de {videoPath}.");
        }
    }

    // ---- funções puras (testáveis sem processo) ----

    /// <summary>CSV do ffprobe ("1.234000,5678" por linha) → pacotes. Linhas quebradas ou
    /// com pts N/A (pacote sem timestamp, raro) são ignoradas sem erro.</summary>
    public static VideoPacket[] ParsePackets(string csv)
    {
        var list = new List<VideoPacket>();
        foreach (var line in csv.Split('\n'))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length < 2)
                continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                continue;
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
                continue;
            list.Add(new VideoPacket(pts, size));
        }
        return [.. list];
    }

    /// <summary>Soma os bytes dos pacotes por janela de <paramref name="windowSeconds"/> e
    /// converte para kbps médio. Janelas cobrem [0..durationSeconds]; a última corta na
    /// duração (o kbps dela usa o vão real — janela parcial não subestima por falta de tempo).
    /// Os tempos são os do ESPAÇO em que os pacotes vêm: tempos físicos no arquivo comum,
    /// tempos VIRTuais na composição de capítulos ordenados.</summary>
    public static List<BitrateWindow> Aggregate(
        IReadOnlyList<VideoPacket> packets, double durationSeconds, double windowSeconds = WindowSeconds)
    {
        var windows = new List<BitrateWindow>();
        if (durationSeconds <= 0 || windowSeconds <= 0)
            return windows;

        var count = Math.Max(1, (int)Math.Ceiling(durationSeconds / windowSeconds));
        var bytes = new long[count];
        foreach (var p in packets)
        {
            if (p.Bytes <= 0 || p.PtsSeconds < 0)
                continue;
            var idx = (int)(p.PtsSeconds / windowSeconds);
            if (idx < 0) idx = 0;
            if (idx >= count) idx = count - 1; // pacote da última borda/arredondamento
            bytes[idx] += p.Bytes;
        }

        for (var i = 0; i < count; i++)
        {
            var start = i * windowSeconds;
            var end = Math.Min(start + windowSeconds, durationSeconds);
            if (end - start <= 0)
                break;
            var kbps = bytes[i] * 8 / (end - start) / 1000.0;
            windows.Add(new BitrateWindow(start, end, kbps));
        }
        return windows;
    }

    /// <summary>Tamanhos de bloco da barra colorida, do mais grosso ao mais fino. Todos são
    /// múltiplos da janela da curva, então os blocos casam com as janelas sem borda torta.</summary>
    private static readonly double[] BandSteps = [60, 30, 20, 15, 10, WindowSeconds];

    /// <summary>Tamanho do bloco da barra para a janela visível do gráfico: o mais grosso que
    /// mantém cada bloco em até <paramref name="maxBlockPx"/> pixels — 1 minuto com o episódio
    /// inteiro na tela; com o zoom o passo afina até a própria janela da curva (5 s), então a
    /// barra nunca vira um bloco só e continua dizendo algo onde o usuário está olhando.</summary>
    public static double BandSecondsFor(double viewSpan, double plotWidth, double maxBlockPx = 120)
    {
        if (viewSpan <= 0 || plotWidth <= 0 || maxBlockPx <= 0)
            return BandSteps[0];
        foreach (var step in BandSteps)
            if (step / viewSpan * plotWidth <= maxBlockPx)
                return step;
        return BandSteps[^1];
    }

    /// <summary>Blocos da barra colorida: média ponderada (pelo vão real) das janelas de cada
    /// faixa de <paramref name="blockSeconds"/> alinhada a partir de 0 — blocos alinhados no
    /// tempo ficam colados na curva quando a janela do zoom desliza. A janela entra no bloco do
    /// seu início (todo passo é múltiplo da janela de 5 s; a última pode ficar parcial e pesa o
    /// vão real dela). O passo vem de <see cref="BandSecondsFor"/>; o chamador recorta os
    /// blocos na janela visível.</summary>
    public static List<BitrateWindow> AggregateBands(BitrateProfile profile, double blockSeconds = 60)
    {
        var bands = new List<BitrateWindow>();
        if (profile.Windows.Count == 0 || profile.DurationSeconds <= 0 || blockSeconds <= 0)
            return bands;

        var count = Math.Max(1, (int)Math.Ceiling(profile.DurationSeconds / blockSeconds));
        var seconds = new double[count];
        var weighted = new double[count];
        foreach (var w in profile.Windows)
        {
            var span = Math.Max(0, w.End - w.Start);
            if (span <= 0)
                continue;
            var idx = Math.Clamp((int)(w.Start / blockSeconds), 0, count - 1);
            seconds[idx] += span;
            weighted[idx] += w.Kbps * span;
        }
        for (var i = 0; i < count; i++)
        {
            if (seconds[i] <= 0)
                continue;
            var start = i * blockSeconds;
            bands.Add(new BitrateWindow(
                start, Math.Min(start + blockSeconds, profile.DurationSeconds), weighted[i] / seconds[i]));
        }
        return bands;
    }

    /// <summary>Cor do bloco na régua GLOBAL mínimo/média/pico do cabeçalho (não muda com o
    /// zoom: um trecho vermelho continua vermelho ao aproximar): até a MÉDIA é verde (leve),
    /// da média até o MEIO do vão médio→pico é amarelo, acima disso é vermelho (perto do
    /// pico). O mínimo entra na régua exibida, não no corte.</summary>
    public static BitrateBandLevel ClassifyBand(double kbps, double avgKbps, double maxKbps)
    {
        if (kbps <= avgKbps)
            return BitrateBandLevel.Low;
        return kbps <= (avgKbps + maxKbps) / 2.0 ? BitrateBandLevel.Mid : BitrateBandLevel.High;
    }

    /// <summary>Agrupa os blocos de <paramref name="blockSeconds"/> (1 minuto na divisão por
    /// cores) em CORRIDAS de MESMA cor — blocos consecutivos com o mesmo <see cref="BitrateBandLevel"/>
    /// viram uma corrida só, que acaba quando a cor muda (Verde, Verde, Amarelo, Vermelho,
    /// Amarelo, Amarelo → 4 corridas). O kbps da corrida é a média PONDERADA pelo vão dos
    /// blocos (o último pode ser parcial e pesa menos). É a base da divisão automática de
    /// capítulos temporários por cor.</summary>
    public static List<BitrateRun> GroupRunsByLevel(BitrateProfile profile, double blockSeconds = 60)
    {
        var runs = new List<BitrateRun>();
        if (profile.Windows.Count == 0 || profile.DurationSeconds <= 0 || blockSeconds <= 0)
            return runs;

        var avg = profile.AverageKbps;
        var max = profile.MaxKbps;
        foreach (var block in AggregateBands(profile, blockSeconds))
        {
            var level = ClassifyBand(block.Kbps, avg, max);
            var span = Math.Max(0, block.End - block.Start);
            if (span <= 0)
                continue;
            if (runs.Count > 0 && runs[^1].Level == level)
            {
                // mesma cor: estende a corrida e re-pondera a média com o vão real do bloco
                var prev = runs[^1];
                var prevSpan = Math.Max(0, prev.End - prev.Start);
                runs[^1] = prev with
                {
                    End = block.End,
                    Kbps = (prev.Kbps * prevSpan + block.Kbps * span) / (prevSpan + span),
                };
            }
            else
            {
                runs.Add(new BitrateRun(block.Start, block.End, level, block.Kbps));
            }
        }
        return runs;
    }

    /// <summary>Nome do arquivo de cache: stem + 8 hex do SHA-256 do caminho (mesmo padrão
    /// do ChapterEditsStore), com extensão .packets.</summary>
    public static string CachePathFor(string dir, string videoPath)
    {
        var full = Path.GetFullPath(videoPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())));
        var stem = ChapterService.SanitizeTitle(Path.GetFileNameWithoutExtension(full));
        return Path.Combine(dir, $"{stem}-{hash[..8].ToLowerInvariant()}.packets");
    }

    /// <summary>Header "v1|caminho|tamanho|mtimeUtcTicks" + uma linha "pts,bytes" por pacote.
    /// O header valida o cache: arquivo que mudou (edição, re-mux) tem tamanho/mtime novo
    /// e o cache antigo é descartado, não servido.</summary>
    public static string SerializePackets(string videoPath, long length, long mtimeUtcTicks, VideoPacket[] packets)
    {
        var sb = new StringBuilder(packets.Length * 16 + 128);
        sb.Append("v1|").Append(Path.GetFullPath(videoPath))
          .Append('|').Append(length.ToString(CultureInfo.InvariantCulture))
          .Append('|').Append(mtimeUtcTicks.ToString(CultureInfo.InvariantCulture))
          .Append('\n');
        foreach (var p in packets)
        {
            sb.Append(p.PtsSeconds.ToString("0.######", CultureInfo.InvariantCulture))
              .Append(',')
              .Append(p.Bytes.ToString(CultureInfo.InvariantCulture))
              .Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Recebe o conteúdo de um cache e devolve os pacotes — ou null quando o
    /// header não casa com o arquivo atual (caminho/tamanho/mtime diferentes = obsoleto).</summary>
    public static VideoPacket[]? DeserializePackets(
        string content, string videoPath, long length, long mtimeUtcTicks)
    {
        var newline = content.IndexOf('\n');
        if (newline <= 0)
            return null;
        var header = content[..newline].Split('|');
        if (header.Length != 4 || header[0] != "v1")
            return null;
        if (header[1] != Path.GetFullPath(videoPath))
            return null;
        if (!long.TryParse(header[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len) || len != length)
            return null;
        if (!long.TryParse(header[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) || ticks != mtimeUtcTicks)
            return null;

        return ParsePackets(content[(newline + 1)..]);
    }
}
