namespace PzServerUi.Application;

public sealed class ServerDataDirectory(string defaultFolder, string selectionFile)
{
    public string DefaultFolder { get; } = Path.GetFullPath(defaultFolder);

    public string SelectedFolder
    {
        get
        {
            string value;
            try { value = File.ReadAllText(selectionFile); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { return DefaultFolder; }

            if (value.Length == 0)
                return DefaultFolder;
            return NormalizeOverride(value)
                ?? throw new InvalidDataException("Сохранённый путь к данным сервера недействителен.");
        }
    }

    public InstallationSelection Select(string? folder)
    {
        var path = folder is null ? DefaultFolder : NormalizeOverride(folder);
        if (path is null)
            return new(false, "Выбери абсолютный путь на локальном диске без специальных символов командной строки.");
        var useDefault = string.Equals(path, DefaultFolder, StringComparison.OrdinalIgnoreCase);
        if (!useDefault && !Directory.Exists(path))
            return new(false, "Папка данных недоступна или не существует.");

        var staged = selectionFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(selectionFile))!);
            File.WriteAllText(staged, useDefault ? "" : path);
            File.Move(staged, selectionFile, overwrite: true);
            return new(true, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(false, "Не удалось сохранить папку данных. Проверь доступ к настройкам приложения.");
        }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? NormalizeOverride(string path)
    {
        // The vendor .bat expands its arguments in cmd.exe. Do not pass shell
        // expansion characters through, even if a directory with that name exists.
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || path.IndexOfAny(['"', '%', '!', '^', '&', '|', '<', '>', '(', ')']) >= 0
            || path.Any(char.IsControl))
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        { return null; }
    }
}
