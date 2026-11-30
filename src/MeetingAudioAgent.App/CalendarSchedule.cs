using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MeetingAudioAgent.App;

internal static class CalendarSchedule
{
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;
    private const int TimeTrigger = 1;
    private const int ExecutableAction = 0;
    private const int IgnoreNewInstance = 2;
    private const string TaskPrefix = "Unmute Calendar Sync ";
    private const string ArgumentsPrefix = "--calendar-sync --data-dir ";

    internal static void Configure(string dataRoot, bool enabled)
    {
        WithTaskFolder(folder =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "|" + dataRoot.ToUpperInvariant())))[..16];
            var name = TaskPrefix + suffix;
            var current = TryGetTask(folder, name);
            if (!enabled)
            {
                if (current is not null) folder.Root.DeleteTask(name, 0);
                return false;
            }

            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位 Unmute 程序。");
            var path = Path.TrimEndingDirectorySeparator(dataRoot);
            if (path.EndsWith(Path.DirectorySeparatorChar)) path += Path.DirectorySeparatorChar;
            var arguments = $"{ArgumentsPrefix}\"{path}\"";
            if (current is not null && (bool)current.Enabled)
            {
                dynamic action = current.Definition.Actions.Item(1);
                if (string.Equals((string)action.Path, executable, StringComparison.OrdinalIgnoreCase)
                    && string.Equals((string)action.Arguments, arguments, StringComparison.Ordinal)) return true;
            }

            dynamic definition = folder.Connection.NewTask(0);
            definition.RegistrationInfo.Description = "Refreshes calendars configured in Unmute for the current Windows user.";
            definition.Principal.UserId = owner;
            definition.Principal.LogonType = InteractiveToken;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.MultipleInstances = IgnoreNewInstance;
            definition.Settings.ExecutionTimeLimit = "PT10M";

            dynamic trigger = definition.Triggers.Create(TimeTrigger);
            trigger.StartBoundary = DateTime.Now.AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            trigger.Repetition.Interval = "PT15M";
            trigger.Enabled = true;
            dynamic executableAction = definition.Actions.Create(ExecutableAction);
            executableAction.Path = executable;
            executableAction.Arguments = arguments;
            folder.Root.RegisterTaskDefinition(name, definition, CreateOrUpdate, owner, null, InteractiveToken, null);
            return true;
        });
    }

    internal static bool LegacyWriterActive() => WithTaskFolder(folder =>
    {
        var task = TryGetTask(folder, "CalendarHubSync");
        return task is not null && ((bool)task.Enabled || (int)task.State == 4);
    });

    internal static bool RemoveForCurrentExecutable() => WithTaskFolder(folder =>
    {
        var executable = Environment.ProcessPath;
        if (executable is null) return false;
        using var identity = WindowsIdentity.GetCurrent();
        dynamic tasks = folder.Root.GetTasks(0);
        var names = new List<string>();
        for (var index = 1; index <= (int)tasks.Count; index++)
        {
            dynamic task = tasks.Item(index);
            string name = task.Name;
            if (!name.StartsWith(TaskPrefix, StringComparison.Ordinal)) continue;
            dynamic definition = task.Definition;
            string user = definition.Principal.UserId;
            if (!string.Equals(user, identity.User?.Value, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(user, identity.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(user, Environment.UserName, StringComparison.OrdinalIgnoreCase)) continue;
            if ((int)definition.Actions.Count != 1) continue;
            dynamic action = definition.Actions.Item(1);
            if ((int)action.Type == ExecutableAction && string.Equals((string)action.Path, executable, StringComparison.OrdinalIgnoreCase)
                && ((string)action.Arguments).StartsWith(ArgumentsPrefix, StringComparison.Ordinal)) names.Add(name);
        }
        foreach (var name in names) folder.Root.DeleteTask(name, 0);
        return true;
    });

    private static dynamic? TryGetTask(TaskFolder folder, string name)
    {
        try { return folder.Root.GetTask(name); }
        catch (Exception error) when (error is (COMException or FileNotFoundException) && error.HResult == FileNotFound) { return null; }
    }

    private static T WithTaskFolder<T>(Func<TaskFolder, T> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic connection = Activator.CreateInstance(type)!;
        try
        {
            connection.Connect();
            dynamic root = connection.GetFolder("\\");
            try { return action(new TaskFolder(connection, root)); }
            finally { Marshal.FinalReleaseComObject(root); }
        }
        finally { Marshal.FinalReleaseComObject(connection); }
    }

    private sealed record TaskFolder(dynamic Connection, dynamic Root);
}
