using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Kugutsu.App;

/// <summary>
/// ログオン時に本体を起動するタスクを登録・削除する。インストーラーがSYSTEM権限で実行する。
/// Runキーはエクスプローラーが処理するため、ログオン直後にエクスプローラーが異常終了すると起動されない。
/// </summary>
internal static class StartupTask
{
    private const string TaskName = "Kugutsu";
    private const int FileNotFound = unchecked((int)0x80070002);

    // Task Scheduler 2.0の定数。
    private const int LogonTrigger = 9;
    private const int ExecAction = 0;
    private const int InteractiveToken = 3;
    private const int LeastPrivilege = 0;
    private const int CreateOrUpdate = 6;
    private const int IgnoreNew = 2;
    private const int CompatibilityV2 = 2;

    /// <summary>通常の優先度クラス。タスクの既定値7では通常以下で動く。</summary>
    private const int NormalPriority = 5;

    /// <summary>指定ユーザーのログオン時に本体を起動するタスクを作成または更新する。無効にされたタスクは無効のまま更新する。</summary>
    internal static int Register(string userSid)
    {
        try
        {
            var sid = new SecurityIdentifier(userSid).Value;
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("The executable path is unavailable.");
            var (service, folder) = Connect();
            dynamic? existing = Find(folder);

            var definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "Starts the Kugutsu tray app when the user signs in.";
            definition.Principal.UserId = sid;
            definition.Principal.LogonType = InteractiveToken;
            definition.Principal.RunLevel = LeastPrivilege;

            var settings = definition.Settings;
            settings.Compatibility = CompatibilityV2;
            settings.Enabled = existing is null || (bool)existing.Enabled;
            settings.MultipleInstances = IgnoreNew;
            settings.Priority = NormalPriority;
            // 常駐アプリのため、既定の72時間制限と、バッテリー駆動時の起動抑止・停止を外す。
            settings.ExecutionTimeLimit = "PT0S";
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;

            var trigger = definition.Triggers.Create(LogonTrigger);
            trigger.UserId = sid;
            var action = definition.Actions.Create(ExecAction);
            action.Path = "\"" + executable + "\"";
            action.WorkingDirectory = Path.GetDirectoryName(executable);

            // 登録者（SYSTEM）と管理者は全権、対象ユーザーは参照と手動実行だけを許可する。
            folder.RegisterTaskDefinition(TaskName, definition, CreateOrUpdate, sid, null, InteractiveToken,
                $"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{sid})");
            return 0;
        }
        catch (Exception exception) { return Failure(exception); }
    }

    /// <summary>タスクを削除する。登録がなければ成功とする。</summary>
    internal static int Unregister()
    {
        try
        {
            var (_, folder) = Connect();
            if (Find(folder) is not null) { folder.DeleteTask(TaskName, 0); }
            return 0;
        }
        catch (Exception exception) { return Failure(exception); }
    }

    private static (dynamic Service, dynamic Folder) Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return (service, service.GetFolder("\\"));
    }

    private static dynamic? Find(dynamic folder)
    {
        try { return folder.GetTask(TaskName); }
        catch (Exception exception) when (exception is COMException or FileNotFoundException
            && exception.HResult == FileNotFound) { return null; }
    }

    /// <summary>MSIのログから原因を特定できるよう、HRESULTを終了コードにする。</summary>
    private static int Failure(Exception exception) => exception.HResult != 0 ? exception.HResult : 1;
}
