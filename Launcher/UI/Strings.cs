namespace Meowcrafting;

internal static class Strings
{
    public static string WindowTitle(bool ru) => "Meowcrafting";
    public static string Rules(bool ru) => ru ? "Правила" : "Rules";

    public static string OfflineTab(bool ru) => ru ? "Ник" : "Nickname";
    public static string MicrosoftTab(bool ru) => "Microsoft";
    public static string NicknamePlaceholder(bool ru) => ru ? "Введите никнейм" : "Enter nickname";
    public static string MicrosoftHint(bool ru) => ru ? "Вход откроется в браузере после нажатия «Играть»" : "Sign-in opens in your browser when you press Play";
    public static string SignedInAs(string name, bool ru) => ru ? $"Вы вошли как {name}" : $"Signed in as {name}";
    public static string WaitingForSignIn(bool ru) => ru ? "Ожидание входа..." : "Waiting for sign-in...";
    public static string Logs(bool ru) => ru ? "Логи" : "Logs";
    public static string LogsTitle(bool ru) => ru ? "Логи" : "Logs";
    public static string LogsEmpty(bool ru) => ru ? "Пока пусто. Логи появятся после нажатия «Играть»." : "Nothing yet. Logs appear after you press Play.";
    public static string CopyLog(bool ru) => ru ? "Копировать" : "Copy";
    public static string SaveReport(bool ru) => ru ? "Сохранить отчёт" : "Save report";
    public static string ReportSaved(bool ru) => ru ? "Отчёт сохранён" : "Report saved";
    public static string ReportFailed(bool ru) => ru ? "Не удалось сохранить отчёт" : "Could not save the report";
    public static string Downloading(TransferProgress t, bool ru)
    {
        long done = t.DoneBytes >> 20, total = Math.Max(1, t.TotalBytes >> 20);
        var text = ru ? $"Загрузка сборки: {done} из {total} МБ" : $"Downloading the modpack: {done} of {total} MB";
        if (t.Remaining is not { } left) return text;
        var speed = (t.BytesPerSecond / (1 << 20)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        int seconds = (int)Math.Ceiling(left.TotalSeconds), minutes = (int)Math.Ceiling(left.TotalMinutes);
        var time = seconds < 60 ? (ru ? $"{seconds} с" : $"{seconds} s")
            : minutes < 60 ? (ru ? $"{minutes} мин" : $"{minutes} min")
            : ru ? $"{minutes / 60} ч {minutes % 60} мин" : $"{minutes / 60} h {minutes % 60} min";
        return ru ? $"{text} · {speed} МБ/с · осталось {time}" : $"{text} · {speed} MB/s · {time} left";
    }
    public static string UpdateFailedPlayingOld(string? version, bool ru) => ru
        ? $"Сборка не обновилась. Запущена версия {version ?? "?"}"
        : $"The modpack didn't update. You're playing {version ?? "the installed version"}";
    public static string UpdateFailedPlayingOldDetail(string reason, bool ru) => ru
        ? $"{reason}\nЕсли сервер не пускает, закройте игру и нажмите «Играть» ещё раз."
        : $"{reason}\nIf the server won't let you in, close the game and press Play again.";
    public static string Repair(bool ru) => ru ? "Починить" : "Repair";
    public static string RepairLabel(bool ru) => ru ? "Починить игру" : "Repair the game";
    public static string RepairHint(bool ru) => ru
        ? "Возвращает файлы и конфиги сборки. Миры и управление останутся."
        : "Restores modpack files and configs. Keeps worlds and controls.";
    public static string RepairingStatus(bool ru) => ru ? "Проверка файлов..." : "Checking files...";
    public static string RepairDone(int files, bool ru) => files == 0
        ? (ru ? "Проверка завершена, все файлы в порядке" : "Repair finished, all files were fine")
        : ru ? $"Готово, восстановлено файлов: {files}" : $"Repair finished, files restored: {files}";
    public static string RepairFailed(bool ru) => ru ? "Не удалось починить игру" : "Could not repair the game";
    public static string RepairCancelled(bool ru) => ru ? "Проверка отменена" : "Repair cancelled";
    public static string ViewLog(bool ru) => ru ? "Открыть логи" : "View log";
    public static string LogCopied(bool ru) => ru ? "Скопировано" : "Copied";
    public static string Close(bool ru) => ru ? "Закрыть" : "Close";
    public static string GameCrashed(bool ru) => ru ? "Игра вылетела" : "The game crashed";
    public static string GameCrashedDetail(int code, bool ru) => ru
        ? $"Код выхода {code}. Сохраните отчёт и отправьте файл администраторам."
        : $"Exit code {code}. Save a report and send the file to the admins.";
    public static string AppleSiliconFailed(bool ru) => ru ? "Режим Apple Silicon не сработал" : "Apple Silicon mode didn't work";
    public static string AppleSiliconFailedDetail(bool ru) => ru
        ? "Лаунчер переключился на режим Intel (Rosetta). Нажмите «Играть» ещё раз."
        : "The launcher switched to Intel mode (Rosetta). Press Play again.";
    public static string AppleSiliconLabel(bool ru) => ru ? "Режим Apple Silicon" : "Apple Silicon mode";
    public static string AppleSiliconHint(bool ru) => ru
        ? "Быстрее. Выключите, если игра не запускается: тогда она пойдёт через Rosetta."
        : "Faster. Turn it off if the game won't start; it will run through Rosetta instead.";
    public static string UpdateReady(string version, bool ru) => ru ? $"Доступна новая версия лаунчера {version}" : $"Launcher {version} is ready to install";
    public static string Restart(bool ru) => ru ? "Перезапустить" : "Restart";
    public static string UpdateFailedTitle(bool ru) => ru ? "Не удалось обновить лаунчер" : "Could not update the launcher";
    public static string UpdateFailedDetail(bool ru) => ru ? "Продолжаем работать на текущей версии. Подробности в логах." : "Still running the current version. See Logs for details.";
    public static string VersionLine(string launcher, string? pack, bool ru) => ru
        ? $"Лаунчер {launcher} · Сборка {pack ?? "не установлена"}"
        : $"Launcher {launcher} · Modpack {pack ?? "not installed"}";
    public static string SignOut(bool ru) => ru ? "Выйти" : "Sign out";
    public static string OpenSignInPage(bool ru) => ru ? "Открыть страницу входа" : "Open sign-in page";
    public static string CodeCopied(bool ru) => ru ? "Код скопирован" : "Code copied";

    public static string Play(bool ru) => ru ? "Играть" : "Play";
    public static string Running(bool ru) => ru ? "Игра запущена" : "Running";
    public static string GameRunningStatus(bool ru) => ru ? "Minecraft запущен" : "Minecraft is running";
    public static string Cancel(bool ru) => ru ? "Отмена" : "Cancel";
    public static string Cancelling(bool ru) => ru ? "Отмена..." : "Cancelling...";
    public static string LaunchingStatus(bool ru) => ru ? "Подготовка игры..." : "Preparing launch...";
    public static string CancelledStatus(bool ru) => ru ? "Запуск отменён" : "Launch cancelled";

    public static string SettingsButtonTooltip(bool ru) => ru ? "Настройки" : "Settings";
    public static string SettingsTitle(bool ru) => ru ? "Настройки" : "Settings";
    public static string LanguageLabel(bool ru) => ru ? "Язык" : "Language";
    public static string MemoryLabel(bool ru) => ru ? "Память" : "Memory";
    public static string JvmArgsLabel(bool ru) => ru ? "Аргументы Java" : "Java arguments";
    public static string FormatGb(int mb, bool ru) => (mb / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + (ru ? " ГБ" : " GB");
    public static string MemoryRecommended(int mb, bool ru) => ru ? $"Рекомендуется {FormatGb(mb, ru)}, минимум 4 ГБ" : $"Recommended {FormatGb(mb, ru)}, at least 4 GB";
    public static string OpenFolder(bool ru) => ru ? "Открыть папку" : "Open folder";
    public static string Done(bool ru) => ru ? "Готово" : "Done";

    // Error & validation states
    public static string ErrorPrefixLaunch(bool ru) => ru ? "Не удалось запустить игру" : "Could not launch the game";
    public static string ErrorPrefixFolder(bool ru) => ru ? "Не удалось открыть папку" : "Could not open the folder";
    public static string ErrorPrefixSave(bool ru) => ru ? "Не удалось сохранить настройки" : "Could not save settings";
    public static string ErrorEmptyNickname(bool ru) =>
        ru ? "Введите никнейм для игры без Microsoft-аккаунта." : "Enter a nickname to play offline.";
    public static string ErrorUnknown(bool ru) =>
        ru ? "Произошла неизвестная ошибка." : "An unknown error occurred.";
}
