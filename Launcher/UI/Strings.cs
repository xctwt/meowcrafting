namespace Meowcrafting;

internal static class Strings
{
    public static string WindowTitle(bool ru) => "Meowcrafting";
    public static string Rules(bool ru) => ru ? "Правила" : "Rules";

    public static string OfflineTab(bool ru) => ru ? "Ник" : "Nickname";
    public static string MicrosoftTab(bool ru) => "Microsoft";
    public static string UseMicrosoftLink(bool ru) => ru ? "Есть лицензия? Войти через Microsoft" : "Own Minecraft? Sign in with Microsoft";
    public static string UseNicknameLink(bool ru) => ru ? "Играть по нику" : "Play with a nickname instead";
    public static string NicknamePlaceholder(bool ru) => ru ? "Введите никнейм" : "Enter nickname";
    public static string NicknameTooltip(bool ru) => ru ? "Имя игрока для офлайн-входа" : "Player name for offline login";
    public static string MicrosoftReady(bool ru) => ru ? "Аккаунт Microsoft" : "Microsoft account";
    public static string MicrosoftHint(bool ru) => ru ? "Окно входа откроется при запуске" : "Browser sign-in opens on launch";

    public static string Play(bool ru) => ru ? "ИГРАТЬ" : "PLAY";
    public static string Cancel(bool ru) => ru ? "ОТМЕНА" : "CANCEL";
    public static string Cancelling(bool ru) => ru ? "Отмена запуска..." : "Cancelling launch...";
    public static string ReadyStatus(bool ru) => ru ? "Готово к запуску" : "Ready to play";
    public static string LaunchingStatus(bool ru) => ru ? "Подготовка игры..." : "Preparing launch...";
    public static string CancelledStatus(bool ru) => ru ? "Запуск отменён" : "Launch cancelled";

    public static string SettingsButtonTooltip(bool ru) => ru ? "Настройки" : "Settings";
    public static string SettingsTitle(bool ru) => ru ? "Настройки" : "Settings";
    public static string LanguageLabel(bool ru) => ru ? "Язык" : "Language";
    public static string MemoryLabel(bool ru) => ru ? "Память" : "Memory";
    public static string JvmArgsLabel(bool ru) => ru ? "Аргументы Java" : "Java arguments";
    public static string FormatGb(int mb, bool ru) => (mb / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + (ru ? " ГБ" : " GB");
    public static string MemoryRecommended(int mb, bool ru) => ru ? $"Рекомендуется {FormatGb(mb, ru)}, минимум 4 ГБ" : $"Recommended {FormatGb(mb, ru)}, at least 4 GB";
    public static string MemoryHint(bool ru) => ru ? "0: автоматически" : "0 for automatic allocation";
    public static string MemoryPlaceholder(bool ru) => "0";
    public static string AutoRam(bool ru) => ru ? "Авто" : "Auto";
    public static string DataFolderLabel(bool ru) => ru ? "Папка игры" : "Data folder";
    public static string OpenFolder(bool ru) => ru ? "Открыть папку" : "Open folder";
    public static string Done(bool ru) => ru ? "Готово" : "Done";
    public static string RamChipTooltip(bool ru) => ru ? "Изменить выделение памяти" : "Configure memory allocation";

    public static string FormatRamBadge(int memoryMb, bool ru)
    {
        if (memoryMb <= 0)
            return ru ? "ОЗУ: Авто" : "RAM: Auto";
        return ru ? $"ОЗУ: {memoryMb} МБ" : $"RAM: {memoryMb} MB";
    }

    public static string FormatRamOption(int mb, bool ru)
    {
        if (mb == 0)
            return AutoRam(ru);
        var gb = mb / 1024;
        return ru ? $"{gb} ГБ" : $"{gb} GB";
    }

    // Error & validation states
    public static string ErrorPrefixLaunch(bool ru) => ru ? "Не удалось запустить игру" : "Could not launch the game";
    public static string ErrorPrefixFolder(bool ru) => ru ? "Не удалось открыть папку" : "Could not open the folder";
    public static string ErrorPrefixSave(bool ru) => ru ? "Не удалось сохранить настройки" : "Could not save settings";
    public static string ErrorEmptyNickname(bool ru) =>
        ru ? "Введите никнейм для игры без Microsoft-аккаунта." : "Enter a nickname to play offline.";
    public static string ErrorInvalidMemory(bool ru) =>
        ru ? "Укажите 0 (авто) или значение от 512 до 131072 МБ." : "Enter 0 (auto) or a value from 512 to 131072 MB.";
    public static string ErrorUnknown(bool ru) =>
        ru ? "Произошла неизвестная ошибка." : "An unknown error occurred.";
    public static string DismissTooltip(bool ru) => ru ? "Закрыть" : "Dismiss";
    public static string CopyErrorTooltip(bool ru) => ru ? "Настройки можно изменить без перезапуска" : "Adjust settings and try again";
    public static string LangSwitchTooltip(bool ru) => ru ? "Switch to English" : "Переключить на русский";
    public static string CloseTooltip(bool ru) => ru ? "Закрыть (Esc)" : "Close (Esc)";
}
