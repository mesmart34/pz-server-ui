using PzServerUi.Application;

namespace PzServerUi;

public partial class InstallationPage
{
    private bool _choosingDataFolder;

    private string? CacheOverride(ServerProfiles profiles) =>
        string.Equals(profiles.DataDirectory, _dataDirectory.DefaultFolder, StringComparison.OrdinalIgnoreCase)
            ? null : profiles.DataDirectory;

    private void UseDataFolder(string folder)
    {
        _profiles = new ServerProfiles(folder);
        _dataFolderReady = true;
        _external = null;
        ShowDataFolderPath(folder);
        RefreshProfiles();
    }

    private void ShowDataFolderPath(string path)
    {
        DataFolderLabel.Text = CompactDataFolderPath.Text = path;
        ToolTipProperties.SetText(DataFolderLabel, path);
        ToolTipProperties.SetText(CompactDataFolderPath, path);
    }

    private async void OnServerDataFolderClicked(object? sender, EventArgs e)
    {
        if (_choosingDataFolder || _closeInProgress)
            return;

        _choosingDataFolder = true;
        try
        {
            const string choose = "Выбрать папку…";
            const string reset = "Вернуть стандартную";
            var current = _dataFolderReady ? _profiles.DataDirectory : "не определена";
            var action = await DisplayActionSheetAsync($"Папка данных: {current}", "Отмена", null, choose, reset);
            string? folder = null;
            if (action == choose)
            {
                folder = await PickFolderAsync();
                if (folder is null)
                    return;
            }
            else if (action != reset)
                return;

            if (_closeInProgress)
                return;
            if (_launching.Count > 0)
            {
                ShowMessage("Дождись завершения команды запуска, прежде чем менять папку данных.");
                return;
            }

            var result = _dataDirectory.Select(folder);
            if (!result.Accepted)
            {
                ShowMessage(result.Error!);
                return;
            }

            UseDataFolder(_dataDirectory.SelectedFolder);
            ShowMessage(_launches.PendingShutdownProfiles().Count > 0
                ? "Папка данных сохранена. Работающие сеансы не изменились. Чтобы управлять ими, вернись к их папке данных."
                : "Папка данных сохранена. Файлы и сохранённые миры не переносились.");
            await RefreshExternalServersAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Runtime.InteropServices.COMException)
        {
            ShowMessage("Не удалось открыть папку данных. Проверь доступ и попробуй снова.");
        }
        finally { _choosingDataFolder = false; }
    }
}
