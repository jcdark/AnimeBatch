using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace AnimeBatch.Core.Services;

/// <summary>Uma parte resolvida de um episódio com capítulos ordenados. Cortes
/// (StartSeconds/EndSeconds) são tempos DENTRO de <see cref="SourcePath"/>; SourcePath
/// null = o próprio arquivo do episódio.</summary>
public record OrderedPart(int Number, string Title, string? SourcePath, double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => EndSeconds - StartSeconds;
}

/// <summary>Resultado da resolução dos links de um episódio. Null quando o arquivo não usa
/// capítulos ordenados. <see cref="MissingChapter"/> preenchido = havia link não resolvido e
/// NADA foi resolvido (fallback total para o comportamento antigo).</summary>
public record OrderedResolution(IReadOnlyList<OrderedPart> Parts, string? MissingChapter = null)
{
    public bool Failed => MissingChapter is not null;
}

/// <summary>
/// Resolvedor de capítulos ordenados do Matroska (EditionFlagOrdered + ChapterSegmentUID):
/// o capítulo Opening/Ending do episódio aponta para OUTRO arquivo da mesma pasta (os MKVs
/// de NCOP/NCED do release), identificado pelo segment UID — e o player costura a linha do
/// tempo virtual. ffprobe/ffmpeg NÃO seguem esses links (achatam os capítulos com início 0 e
/// enxergam só o segmento físico), então quem monta o plano é o mkvextract (XML de capítulos)
/// + mkvmerge -J (segment UID de cada candidato da pasta). A conversão resultante corta cada
/// parte do seu arquivo de origem e o merge junta na ordem da edição — linha do tempo única.
/// </summary>
public class OrderedChaptersService(string mkvExtractPath, string mkvMergePath)
{
    /// <summary>segment_uid → caminho, cache POR PASTA (mkvmerge -J por arquivo é caro;
    /// a pasta da série tem os mesmos candidatos para todos os episódios).</summary>
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> FolderUidCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolve os links do episódio. Null = não usa capítulos ordenados;
    /// OrderedResolution com Failed = usa mas faltou arquivo linkado (chamador faz fallback
    /// + avisa o usuário). Lookup de UID pode ser injetado para testes.</summary>
    public async Task<OrderedResolution?> ResolveAsync(
        string episodePath, Func<string, string?>? uidLookup = null, CancellationToken ct = default)
    {
        var (xml, ok) = ProcessRunner.Capture(mkvExtractPath, ["chapters", episodePath], 15_000);
        if (!ok)
            return null;
        var atoms = ParseChaptersXml(xml);
        if (atoms.Count == 0 || atoms.All(a => a.SegmentUid is null))
            return null; // edição simples — fluxo de sempre

        ct.ThrowIfCancellationRequested();
        var lookup = uidLookup ?? UidLookupFor(Path.GetDirectoryName(episodePath)!);
        var parts = new List<OrderedPart>(atoms.Count);
        foreach (var a in atoms)
        {
            if (a.Duration <= 0)
                continue;
            string? source = null;
            if (a.SegmentUid is not null)
            {
                source = lookup(a.SegmentUid);
                if (source is null)
                    return new OrderedResolution([], a.Title); // faltou arquivo — fallback total
            }
            parts.Add(new OrderedPart(parts.Count + 1, a.Title, source, a.Start, a.End));
        }
        return parts.Count == 0 ? null : new OrderedResolution(parts);
    }

    /// <summary>Lookup de segment UID para a pasta (cacheado): mapeia uid → caminho do mkv.
    /// Falha de leitura de um candidato só o deixa fora do mapa.</summary>
    private Func<string, string?> UidLookupFor(string folder)
    {
        var map = FolderUidCache.GetOrAdd(folder, _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        if (map.IsEmpty)
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*.mkv"))
            {
                var (json, ok) = ProcessRunner.Capture(mkvMergePath, ["-J", f], 20_000);
                if (!ok)
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("container", out var container) &&
                        container.TryGetProperty("properties", out var props) &&
                        props.TryGetProperty("segment_uid", out var uid) &&
                        uid.GetString() is { Length: > 0 } u)
                        map[u] = f;
                }
                catch (JsonException)
                {
                    // arquivo estranho — segue sem ele
                }
            }
        }
        return uid => map.TryGetValue(uid, out var path) ? path : null;
    }

    public sealed record ChapterAtom(string Title, double Start, double End, string? SegmentUid)
    {
        public double Duration => End - Start;
    }

    /// <summary>Parse do XML do mkvextract chapters. Cada ChapterAtom vira um capítulo com o
    /// PRIMEIRO ChapterDisplay (títulos multi-idioma repetem o mesmo tempo); SegmentUid é o
    /// hex do arquivo linkado (null quando o capítulo vive no próprio episódio). Xml inválido
    /// ou sem ChapterAtom → lista vazia (chamador cai no fluxo normal).</summary>
    public static List<ChapterAtom> ParseChaptersXml(string xml)
    {
        var result = new List<ChapterAtom>();
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return result;
        }

        foreach (var atom in doc.Descendants("ChapterAtom"))
        {
            var start = ParseTimestamp(atom.Element("ChapterTimeStart")?.Value);
            var end = ParseTimestamp(atom.Element("ChapterTimeEnd")?.Value);
            if (start is null)
                continue;
            var title = atom.Descendants("ChapterString").FirstOrDefault()?.Value ?? "";
            var uid = atom.Element("ChapterSegmentUID")?.Value.Trim();
            if (string.IsNullOrEmpty(uid))
                uid = null;
            result.Add(new ChapterAtom(title.Trim(), start.Value, end ?? start.Value, uid));
        }
        return result;
    }

    /// <summary>"00:01:28.272000000" → 88.272; null quando ausente/ilegível.</summary>
    public static double? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var parts = value.Split(':');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
            return null;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            return null;
        return h * 3600 + m * 60 + s;
    }
}
