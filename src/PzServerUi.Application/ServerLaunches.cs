using System.Diagnostics;
using System.ComponentModel;
using System.Text.RegularExpressions;

namespace PzServerUi.Application;

public interface IServerLaunchProcess : IDisposable
{
    bool HasExited { get; }
    bool ExitConfirmed { get; }
    bool ReadinessConfirmed { get; }
    void RequestGracefulStop();
    string ReadConsoleTail();
    Task SendConsoleLineAsync(string line);
}

public enum ServerSessionStatus
{
    NotObserved,
    Starting,
    Running,
    StartupFailed,
    Ended,
    Stopping,
    Stopped,
    StopUnconfirmed,
}

public sealed record ServerLaunchResult(bool Started, string Message);
public sealed record ServerStopResult(bool Accepted, string? Error = null);

public sealed class ServerLaunches(Func<ProcessStartInfo, IServerLaunchProcess> startProcess)
{
    private static readonly Regex SafeProfileName = new(
        @"\A[\p{L}\p{N}_][\p{L}\p{M}\p{N} _.-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex DedicatedCommand = new(
        """^\s*@?\s*(?:"\.\\jre(?:64|32)?\\bin\\java\.exe"|\.\\jre(?:64|32)?\\bin\\java\.exe)\s+.+?\bzombie\.network\.GameServer\b(?<args>.*)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArgumentForwarding = new(
        @"(?:^|\s)(?:%\*|%1\s+%2)(?=\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex ThreeArguments = new(
        @"(?:^|\s)%1\s+%2\s+%3(?=\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex LauncherDirectory = new(
        """^\s*@?\s*cd\s+/d\s+"%~dp0"\s*$""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FixedServerOptions = new(
        @"(?:^|\s|[""=])(?:-servername\b|-cachedir\b|-Duser\.home=)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FixedPortOptions = new(
        @"(?:^|\s|[""=])-(?:port|udpport)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public ServerLaunches() : this(WindowsSessionLauncher.Start) { }

    public string ReadConsole(ServerProfile profile)
    {
        lock (_gate)
            return _sessions.GetValueOrDefault(profile.ConfigurationPath)?.Process?.ReadConsoleTail() ?? "";
    }

    public async Task<string?> SendConsoleLineAsync(ServerProfile profile, string line)
    {
        if (line.Length > 1024 || line.Any(char.IsControl))
            return "Введи одну строку длиной до 1024 символов без управляющих символов.";

        IServerLaunchProcess process;
        lock (_gate)
        {
            if (Observe(profile.ConfigurationPath) is not (ServerSessionStatus.Starting or ServerSessionStatus.Running))
                return "Консоль этого сеанса недоступна.";
            process = _sessions[profile.ConfigurationPath].Process!;
        }

        try
        {
            await process.SendConsoleLineAsync(line);
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            // Do not put the entered command or password into diagnostics.
            return $"Не удалось передать ввод ({error.GetType().Name}, 0x{error.HResult:X8}). Проверь состояние сеанса.";
        }
    }

    public IReadOnlyList<string> PendingShutdownProfiles()
    {
        lock (_gate)
            return _sessions.Keys.Where(key => Observe(key) is ServerSessionStatus.Starting
                or ServerSessionStatus.Running or ServerSessionStatus.Stopping
                or ServerSessionStatus.StopUnconfirmed).Select(key => _sessions[key].Profile.Name).ToArray();
    }

    public void RequestShutdownStops()
    {
        lock (_gate)
        {
            foreach (var (key, session) in _sessions)
            {
                // During first launch stdin can be a password prompt rather than a command console.
                if (Observe(key) == ServerSessionStatus.Running)
                    RequestStop(session.Profile);
            }
        }
    }

    public ServerStopResult RequestStop(ServerProfile profile)
    {
        lock (_gate)
        {
            if (Observe(profile.ConfigurationPath) != ServerSessionStatus.Running)
                return new(false, "Можно остановить только работающий сеанс, запущенный из панели.");

            var session = _sessions[profile.ConfigurationPath];
            try
            {
                session.Process!.RequestGracefulStop();
                session.Status = ServerSessionStatus.Stopping;
                return new(true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new(false, $"Не удалось передать запрос остановки: {error.Message}");
            }
        }
    }

    public ServerSessionStatus GetStatus(ServerProfile profile)
    {
        lock (_gate)
            return Observe(profile.ConfigurationPath);
    }

    public ServerLaunchResult Start(string? installationFolder, ServerProfile profile, string? cacheDirectory = null)
    {
        lock (_gate)
        {
            try
            {
                if (Observe(profile.ConfigurationPath) is ServerSessionStatus.Starting or ServerSessionStatus.Running
                    or ServerSessionStatus.Stopping or ServerSessionStatus.StopUnconfirmed)
                    return Reject("Окно запуска этого профиля ещё открыто. Второй запуск не выполнен.");

                if (string.IsNullOrWhiteSpace(installationFolder))
                    return Reject("Сначала выбери папку Dedicated Server.");

                if (!Path.IsPathFullyQualified(installationFolder)
                    || installationFolder.StartsWith(@"\\", StringComparison.Ordinal))
                    return Reject("Для запуска выбери папку Dedicated Server на диске с буквой, не по сетевому пути.");

                if (!File.Exists(profile.ConfigurationPath))
                    return Reject("Файл настроек профиля не найден. Обнови список профилей.");

                if (!SafeProfileName.IsMatch(profile.Name) || profile.Name.EndsWith(' ') || profile.Name.EndsWith('.'))
                    return Reject("Это имя профиля нельзя безопасно передать штатному Windows-лаунчеру.");

                var cacheArgument = "";
                if (cacheDirectory is not null)
                {
                    if (ServerDataDirectory.NormalizeOverride(cacheDirectory) is not { } root
                        || !string.Equals(Path.GetFullPath(profile.ConfigurationPath),
                            Path.Combine(root, "Server", profile.Name + ".ini"), StringComparison.OrdinalIgnoreCase))
                        return Reject("Профиль не соответствует выбранной папке данных. Обнови список профилей.");
                    // A drive root ends in a backslash; append a dot so it cannot escape the closing quote.
                    // Batch positional parameters split on unquoted '=' as well as spaces.
                    cacheArgument = $" \"-cachedir={(Path.EndsInDirectorySeparator(root) ? root + "." : root)}\"";
                }

                var launcher = DedicatedServerInstallation.FindLauncher(installationFolder);
                if (launcher is null)
                    return Reject("В выбранной установке не найден штатный файл запуска Dedicated Server.");

                if (!PrepareLauncher(Path.Combine(installationFolder, launcher), cacheDirectory is not null,
                    out var overridesPorts, out var cachedirScript))
                    return Reject(overridesPorts
                        ? "Лаунчер переопределяет игровые UDP-порты. Панель не может проверить порты из файла настроек. Запуск отменён."
                        : cacheDirectory is null
                            ? "Панель не смогла подтвердить, что этот лаунчер принимает имя профиля. Запуск отменён."
                            : "Панель не смогла подтвердить, что этот лаунчер принимает имя профиля и -cachedir. Запуск отменён.");

                var ports = ServerGamePorts.Read(profile.ConfigurationPath);
                if (FindPortConflict(ports) is { } conflict)
                    return Reject(conflict);

                // The installation path is passed as the working directory, never interpreted by cmd.
                var command = cachedirScript is null ? $"/d /v:off /c .\\{launcher}"
                    : "/d /v:off /s /c \"\"%PZ_PANEL_SESSION_BATCH%\"";
                var request = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    WorkingDirectory = installationFolder,
                    Arguments = $"{command} -servername \"{profile.Name}\"{cacheArgument}",
                    UseShellExecute = false,
                };
                request.Environment.Remove(WindowsSessionLauncher.PreparedBatch);
                if (cachedirScript is not null)
                    request.Environment[WindowsSessionLauncher.PreparedBatch] = cachedirScript;
                _sessions[profile.ConfigurationPath] = new(profile, startProcess(request), ports);
                return new(true, "Команда запуска передана. Готовность сервера ещё не подтверждена.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or Win32Exception or InvalidOperationException)
            {
                return Reject($"Не удалось запустить профиль: {error.Message}");
            }
        }
    }

    private string? FindPortConflict(ServerGamePorts ports)
    {
        // Start holds _gate: another click cannot slip in before this session reserves its ports.
        foreach (var (key, session) in _sessions)
        {
            var status = Observe(key);
            var name = session.Profile.Name;
            if (status is not (ServerSessionStatus.Starting or ServerSessionStatus.Running
                or ServerSessionStatus.Stopping or ServerSessionStatus.StopUnconfirmed))
                continue;
            if (session.Ports.Contains(ports.DefaultPort))
                return $"UDP {ports.DefaultPort} уже используется или зарезервирован профилем «{name}». Запуск отменён.";
            if (session.Ports.Contains(ports.UdpPort))
                return $"UDP {ports.UdpPort} уже используется или зарезервирован профилем «{name}». Запуск отменён.";
        }

        var occupied = ServerGamePorts.ReadOccupiedUdpPorts();
        var conflicts = new[] { ports.DefaultPort, ports.UdpPort }
            .Where(occupied.Contains)
            .Select(port => $"UDP {port}").ToArray();
        return conflicts.Length == 0 ? null
            : $"Заняты локальные порты: {string.Join(", ", conflicts)}. Запуск отменён.";
    }

    private ServerSessionStatus Observe(string key)
    {
        if (!_sessions.TryGetValue(key, out var session))
            return ServerSessionStatus.NotObserved;

        if (session.Process is { } process)
        {
            var ready = session.Status == ServerSessionStatus.Starting && process.ReadinessConfirmed;
            // Exit wins over a readiness signal which was not observed while the launcher was alive.
            if (process.HasExited)
            {
                session.Process = null;
                session.Status = session.Status switch
                {
                    ServerSessionStatus.Running => ServerSessionStatus.Ended,
                    ServerSessionStatus.Stopping when process.ExitConfirmed => ServerSessionStatus.Stopped,
                    ServerSessionStatus.Stopping => ServerSessionStatus.StopUnconfirmed,
                    _ => ServerSessionStatus.StartupFailed,
                };
                process.Dispose();
            }
            else if (ready)
            {
                session.Status = ServerSessionStatus.Running;
            }
        }
        return session.Status;
    }

    private static bool PrepareLauncher(string path, bool needsCacheArgument, out bool overridesPorts, out string? preparedBatch)
    {
        overridesPorts = false;
        preparedBatch = null;
        if (new FileInfo(path).Length > 64 * 1024)
            return false;

        var lines = File.ReadAllLines(path);

        var forwards = false;
        var insertAt = -1;
        var javaLine = -1;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.TrimStart(' ', '\t', '@');
            if (trimmed.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("::", StringComparison.Ordinal))
                continue;
            if (FixedPortOptions.IsMatch(line))
            {
                overridesPorts = true;
                return false;
            }
            if (FixedServerOptions.IsMatch(line))
                return false;
            if (!line.Contains("zombie.network.GameServer", StringComparison.OrdinalIgnoreCase))
                continue;

            var command = DedicatedCommand.Match(line);
            var forwarding = ArgumentForwarding.Match(command.Groups["args"].Value);
            if (forwards || !command.Success || line.IndexOfAny(['&', '|', '<', '>', '^']) >= 0 || !forwarding.Success)
                return false;
            if (needsCacheArgument && forwarding.Value.Trim() != "%*" && !ThreeArguments.IsMatch(command.Groups["args"].Value))
            {
                javaLine = index;
                insertAt = command.Groups["args"].Index + forwarding.Index + forwarding.Length;
            }

            forwards = true;
        }
        if (javaLine >= 0)
        {
            // Stock launchers forward only %1 %2. Preserve their JVM options and
            // relative paths in a per-session copy, never editing the installation.
            for (var index = 0; index < lines.Length; index++)
            {
                if (LauncherDirectory.IsMatch(lines[index]))
                    lines[index] = "@cd /d \"%PZ_PANEL_INSTALL%\"";
                if (lines[index].Any(c => c > 127)
                    || Regex.IsMatch(lines[index], @"%(?:0|~[a-z]*0)", RegexOptions.IgnoreCase))
                    return false;
            }
            lines[javaLine] = lines[javaLine].Insert(insertAt, " %3");
            preparedBatch = string.Join("\r\n", lines) + "\r\n";
        }
        return forwards;
    }

    private static ServerLaunchResult Reject(string message) => new(false, message);

    private sealed class Session(ServerProfile profile, IServerLaunchProcess process, ServerGamePorts ports)
    {
        public ServerProfile Profile { get; } = profile;
        public IServerLaunchProcess? Process { get; set; } = process;
        public ServerGamePorts Ports { get; } = ports;
        public ServerSessionStatus Status { get; set; } = ServerSessionStatus.Starting;
    }
}
