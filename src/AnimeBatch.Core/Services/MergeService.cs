using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AnimeBatch.Core.Services;

/// <summary>Capítulo do snapshot da grade REGULAR, gravado no job quando ele é enfileirado com
/// Calibragem Automática (Job.FinalChaptersJson): os cortes/parts vêm dos blocos de calibragem,
/// mas os marcadores de capítulo do arquivo final continuam saindo desta grade. IsTemporary
/// marca os TRECHOS temporários na grade — viram conteúdo, nunca marcador no final.</summary>
public record FinalChapter(int Number, string Title, double StartSeconds, bool IsTemporary = false);

/// <summary>
/// Concatena as partes com mkvmerge na ordem informada e gera o arquivo de capítulos
/// cumulativos (formato OGM simples). Capítulos da classe Critical participam do vídeo
/// mas NÃO viram capítulos no arquivo final.
/// </summary>
public class MergeService : Queueing.IMergeStage
{
    private readonly string _mkvmerge;

    public MergeService(string mkvmergePath)
    {
        _mkvmerge = mkvmergePath;
    }

    /// <summary>Monta o conteúdo do arquivo de capítulos: TODA parte não-temp/critical emite
    /// seu marcador (duas linhas reais consecutivas de mesmo título são capítulos DISTINTOS
    /// que o usuário editou — o S01E04 perdeu o capítulo 6 quando a emissão colapsava por
    /// título). A ÚNICA recomposição é o par ao redor de um TRECHO TEMPORÁRIO omitido:
    /// [X][temp][continuação de X com o mesmo título] → a continuação não reemite (o temp
    /// partiu o capítulo em duas metades que se recompor). Critical REAL entre iguais é
    /// capítulo de conteúdo próprio — os vizinhos permanecem marcadores distintos.</summary>
    public static string BuildChaptersTxt(IEnumerable<(string Title, double StartSeconds, double EndSeconds, bool IsCritical, bool IsTemporary)> parts)
    {
        var sb = new StringBuilder();
        var cumulative = 0.0;
        var number = 1;
        string? lastSeenNonTemp = null;
        string? titleBeforeTemp = null;
        var pendingRecompose = false;

        foreach (var (title, start, end, isCritical, isTemporary) in parts)
        {
            if (!isCritical)
            {
                var recompose = pendingRecompose && string.Equals(title, titleBeforeTemp, StringComparison.Ordinal);
                if (!recompose)
                {
                    var ts = TimeSpan.FromSeconds(cumulative);
                    sb.AppendLine($"CHAPTER{number:00}={ts:hh\\:mm\\:ss\\.fff}");
                    sb.AppendLine($"CHAPTER{number:00}NAME={title}");
                    number++;
                }
                lastSeenNonTemp = title;
                pendingRecompose = false;
            }
            else
            {
                // só TRECHO temporário partiu um capítulo; critical real não recompara os vizinhos
                titleBeforeTemp = isTemporary ? lastSeenNonTemp : null;
                pendingRecompose = isTemporary;
            }
            cumulative += Math.Max(0, end - start);
        }

        return sb.ToString();
    }

    /// <summary>Serializa o snapshot de capítulos finais gravado no Job (formato compacto e
    /// estável — número, título e início na linha do tempo da ORIGEM, que é a mesma do final
    /// porque os blocos de calibragem cobrem o vídeo inteiro em ordem). tmp marca TRECHOS
    /// temporários: o snapshot guarda a grade INTEIRA (a recomposição das metades só é
    /// possível com o temp no contexto; a decisão fica no BuildFinalChaptersTxt).</summary>
    public static string BuildFinalChaptersJson(IEnumerable<FinalChapter> chapters) =>
        JsonSerializer.Serialize(chapters.Select(c => new
        {
            n = c.Number,
            t = c.Title,
            s = c.StartSeconds,
            tmp = c.IsTemporary,
        }));

    /// <summary>Lê o snapshot gravado no Job; null/inválido → null (o merge cai no
    /// comportamento padrão, que com calibragem resulta em arquivo sem entradas de capítulo).
    /// Snapshots antigos sem "tmp" carregam como não-temporários.</summary>
    public static List<FinalChapter>? ParseFinalChapters(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            var list = new List<FinalChapter>();
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                list.Add(new FinalChapter(
                    c.TryGetProperty("n", out var n) && n.TryGetInt32(out var nv) ? nv : 0,
                    c.TryGetProperty("t", out var t) ? t.GetString() ?? "" : "",
                    c.TryGetProperty("s", out var s) && s.TryGetDouble(out var sv) ? sv : 0,
                    c.TryGetProperty("tmp", out var tmp) && tmp.ValueKind == JsonValueKind.True));
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Capítulos a partir do snapshot: os tempos JÁ são absolutos na linha do tempo do
    /// vídeo (não cumulativos como em BuildChaptersTxt). TRECHOS temporários são pulados; a
    /// linha seguinte recomposta com o capítulo que o temp partiu (mesma regra do
    /// BuildChaptersTxt — linhas reais consecutivas de mesmo título emitem cada uma).</summary>
    public static string BuildFinalChaptersTxt(IEnumerable<FinalChapter> chapters)
    {
        var sb = new StringBuilder();
        var number = 1;
        string? lastSeenNonTemp = null;
        string? titleBeforeTemp = null;
        var pendingRecompose = false;
        foreach (var c in chapters.OrderBy(c => c.StartSeconds))
        {
            if (c.IsTemporary)
            {
                titleBeforeTemp = lastSeenNonTemp;
                pendingRecompose = true;
                continue;
            }
            var recompose = pendingRecompose && string.Equals(c.Title, titleBeforeTemp, StringComparison.Ordinal);
            if (!recompose)
            {
                var ts = TimeSpan.FromSeconds(Math.Max(0, c.StartSeconds));
                sb.AppendLine($"CHAPTER{number:00}={ts:hh\\:mm\\:ss\\.fff}");
                sb.AppendLine($"CHAPTER{number:00}NAME={c.Title}");
                number++;
            }
            lastSeenNonTemp = c.Title;
            pendingRecompose = false;
        }
        return sb.ToString();
    }

    /// <summary>Capítulos CUMULATIVOS para jobs com capítulos ordenados: as partes carregam
    /// tempos de corte DENTRO de arquivos diferentes (a opening vem do CLOP etc.), então a
    /// posição de cada uma na linha do tempo do final é a soma das durações das anteriores —
    /// não o StartSeconds delas. Mesma regra do BuildChaptersTxt: toda parte não-temp emite,
    /// e só a continuação imediata de um TRECHO omitido não reemite.</summary>
    public static string BuildCumulativeChaptersTxt(
        IEnumerable<(string Title, double StartSeconds, double EndSeconds, bool IsCritical, bool IsTemporary)> parts)
    {
        var sb = new StringBuilder();
        var number = 1;
        var cursor = 0.0;
        string? lastSeenNonTemp = null;
        string? titleBeforeTemp = null;
        var pendingRecompose = false;
        foreach (var p in parts)
        {
            var duration = Math.Max(0, p.EndSeconds - p.StartSeconds);
            if (!p.IsCritical)
            {
                var recompose = pendingRecompose && string.Equals(p.Title, titleBeforeTemp, StringComparison.Ordinal);
                if (!recompose)
                {
                    var ts = TimeSpan.FromSeconds(cursor);
                    sb.AppendLine($"CHAPTER{number:00}={ts:hh\\:mm\\:ss\\.fff}");
                    sb.AppendLine($"CHAPTER{number:00}NAME={p.Title}");
                    number++;
                }
                lastSeenNonTemp = p.Title;
                pendingRecompose = false;
            }
            else
            {
                titleBeforeTemp = p.IsTemporary ? lastSeenNonTemp : null;
                pendingRecompose = p.IsTemporary;
            }
            cursor += duration;
        }
        return sb.ToString();
    }

    public async Task MergeAsync(
        IReadOnlyList<(string PartPath, string Title, double StartSeconds, double EndSeconds, bool IsCritical, bool IsTemporary)> parts,
        string finalPath,
        string chaptersPath,
        CancellationToken ct,
        string? chaptersTxtOverride = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        // Override = snapshot dos capítulos regulares (jobs com Calibragem Automática: TODAS as
        // partes são temporárias e o BuildChaptersTxt das partes viria vazio).
        var chaptersTxt = chaptersTxtOverride ?? BuildChaptersTxt(parts.Select(p => (p.Title, p.StartSeconds, p.EndSeconds, p.IsCritical, p.IsTemporary)));
        if (chaptersTxt.Trim().Length > 0)
            await File.WriteAllTextAsync(chaptersPath, chaptersTxt, ct).ConfigureAwait(false);

        var args = new List<string> { "-o", finalPath };
        if (chaptersTxt.Trim().Length > 0)
            args.AddRange(["--chapters", chaptersPath]);

        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
                args.Add("+"); // append ao anterior
            // Partes codificadas pelo HandBrake CARREGAM os capítulos da origem — sem o
            // --no-chapters o mkvmerge prefere os capítulos das entradas e descarta o
            // nosso chapters.txt (o final saía com os capítulos do arquivo original).
            args.Add("--no-chapters");
            args.Add(parts[i].PartPath);
        }

        using var proc = ProcessRunner.Start(_mkvmerge, args);
        var outputTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessRunner.TryKill(proc);
            throw;
        }

        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);

        // mkvmerge: 0 = ok, 1 = avisos (arquivo gerado), >= 2 = erro
        if (proc.ExitCode >= 2)
            throw new InvalidOperationException($"mkvmerge falhou (código {proc.ExitCode}): {ProcessRunner.Truncate(error + " " + output, 800)}");
    }
}
