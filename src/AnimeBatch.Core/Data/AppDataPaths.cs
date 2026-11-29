namespace AnimeBatch.Core.Data;

/// <summary>
/// Pastas de dados do aplicativo em %LOCALAPPDATA%\AnimeBatch — sobrevivem a reinstalação
/// e troca do executável (o pacote portátil pode ser apagado/substituído sem perder nada):
/// o banco SQLite (animebatch.db) e os arquivos de capítulos editados (chapters-edits\).
/// </summary>
public static class AppDataPaths
{
    public static string Root =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimeBatch");

    public static string DbPath => Path.Combine(Root, "animebatch.db");

    public static string ChaptersEditsDir => Path.Combine(Root, "chapters-edits");

    /// <summary>Grades de capítulos da Calibragem Automática (calibracoes\), ao lado do banco.</summary>
    public static string CalibrationsDir => Path.Combine(Root, "calibracoes");

    /// <summary>Cache dos pacotes de vídeo lidos para o gráfico de bitrate (bitrate-profiles\),
    /// ao lado do banco — validado por caminho+tamanho+mtime, reaproveitado entre sessões.</summary>
    public static string BitrateProfilesDir => Path.Combine(Root, "bitrate-profiles");
}
