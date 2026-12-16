using System.IO;
namespace FenceDesk.Services;

public sealed class CategoryDefinition
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Accent { get; init; }
    public required int Order { get; init; }
}

public static class CategoryRules
{
    private static readonly string[] DevKeywords =
    {
        "keil", "arduino", "esp", "idf", "espressif", "canmv", "k210", "kicad", "godot",
        "hbuilder", "hbx", "mounriver", "stm32", "cubemx", "cubeide", "platformio",
        "visual studio", "vscode", "vs code", "python", "node", "nodejs", "git", "putty",
        "winscp", "ssh", "terminal", "powershell", "cmd", "serial", "flash", "download",
        "isp", "programmer", "proteus", "quartus", "vivado", "modelsim", "matlab", "labview",
        "freertos", "rt-thread", "ai-app", "ch340", "ch341", "ch9121", "ch9329", "kflash",
        "esptool", "openocd", "jlink", "st-link", "烧录", "下载器", "串口", "编程", "开发",
        "调试", "编译", "仿真", "单片机", "嵌入式", "代码", "intellij", "pycharm", "webstorm",
        "clion", "android studio", "unity", "unreal", "docker", "postman", "navicat",
        "dbeaver", "xshell", "mobaxterm", "sourcetree", "gitkraken", "eclipse",
        // EDA / 电路设计
        "立创", "嘉立创", "easyeda", "lceda", "altium", "ad20", "pads", "cadence",
        "allegro", "立创商城", "原理图", "pcb",
    };

    private static readonly string[] ChatKeywords =
    {
        "微信", "wechat", "weixin", "qq", "钉钉", "dingtalk", "飞书", "feishu", "lark",
        "telegram", "discord", "whatsapp", "line", "teams", "zoom", "腾讯会议", "wemeet",
        "陌陌", "soul", "探探", "聊天", "通讯",
    };

    /// <summary>音乐/视频播放类：比聊天关键字更具体，要排在它前面判断。</summary>
    private static readonly string[] PlaybackKeywords =
    {
        "qq音乐", "网易云", "cloudmusic", "酷狗", "酷我", "spotify", "potplayer", "vlc",
        "mpc-hc", "foobar", "音乐", "播放器", "影音", "bilibili", "哔哩哔哩",
    };

    private static readonly string[] OfficeKeywords =
    {
        "word", "excel", "powerpoint", "wps", "office", "acrobat", "foxit", "福昕",
        "阅读器", "reader", "notion", "obsidian", "typora", "onenote", "笔记", "文献",
        "zotero", "endnote", "xmind", "mindmaster", "visio",
    };

    private static readonly string[] ToolKeywords =
    {
        "微信", "wechat", "weixin", "qq", "钉钉", "dingtalk", "飞书", "feishu", "lark",
        "百度网盘", "阿里云盘", "夸克", "360", "7-zip", "7zip", "winrar", "bandizip",
        "网易云", "cloudmusic", "qq音乐", "酷狗", "spotify", "迅雷", "thunder", "抖音",
        "tiktok", "快手", "剪映", "capcut", "腾讯会议", "wemeet", "zoom", "teams",
        "edge", "chrome", "firefox", "浏览器", "browser", "输入法", "sogou", "搜狗",
        "驱动", "driver", "管家", "安全", "截图", "snipaste", "录屏", "obs", "播放器",
        "potplayer", "vlc", "格式工厂", "everything", "listary", "utools", "quicker",
        "clash", "v2ray", "telegram", "discord", "notepad", "计算器", "calculator",
    };

    private static readonly string[] DocAppKeywords =
    {
        "word", "excel", "powerpoint", "wps", "office", "acrobat", "foxit", "福昕",
        "阅读器", "reader", "notion", "obsidian", "typora", "onenote", "笔记", "文献",
        "zotero", "endnote", "xmind", "mindmaster", "visio",
    };

    private static readonly string[] MediaAppKeywords =
    {
        "photoshop", "illustrator", "premiere", "after effects", "lightroom", "figma",
        "blender", "c4d", "cinema 4d", "audition", "audacity", "剪映", "capcut",
        "potplayer", "vlc", "mpc-hc", "音乐", "视频", "播放器",
    };

    private static readonly string[] GameKeywords =
    {
        "steam", "game", "游戏", "evil genius", "加速器", "epic", "origin", "battle.net",
        "wegame", "xbox", "minecraft", "英雄联盟", "原神", "崩坏", "永劫", "csgo", "dota",
        "lol", "魔兽", "星际", "模拟器",
        // 质量效应仙女座这类游戏：以前因为 "Andromeda" 里含 "eda" 被误判成 EDA 开发工具
        "mass effect", "andromeda", "质量效应", "仙女座", "ea games", "ubisoft", "gog",
        "riot games", "rockstar", "blizzard", "暴雪", "育碧",
    };

    private static readonly string[] DocExtensions =
    {
        ".doc", ".docx", ".pdf", ".txt", ".md", ".rtf", ".xls", ".xlsx", ".csv",
        ".ppt", ".pptx", ".epub", ".ofd", ".wps", ".pages", ".numbers", ".key",
    };

    private static readonly string[] MediaExtensions =
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg", ".ico", ".psd", ".ai",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".mp3", ".wav", ".flac",
        ".aac", ".m4a", ".ogg",
    };

    private static readonly string[] ProgramExtensions =
    {
        ".lnk", ".url", ".exe", ".msi", ".appx", ".msix", ".bat", ".cmd", ".ps1", ".msc",
        ".reg", ".jar", ".ahk",
    };

    public static readonly CategoryDefinition Dev = new()
    {
        Key = "dev", Title = "开发工具", Accent = "teal", Order = 0,
    };

    public static readonly CategoryDefinition Tools = new()
    {
        Key = "tools", Title = "常用工具", Accent = "blue", Order = 1,
    };

    public static readonly CategoryDefinition Chat = new()
    {
        Key = "chat", Title = "通讯聊天", Accent = "blue", Order = 2,
    };

    public static readonly CategoryDefinition Office = new()
    {
        Key = "office", Title = "办公工具", Accent = "violet", Order = 3,
    };

    /// <summary>
    /// 唯一的"文件"围栏：文件夹、图片、文档、压缩包、音视频…… 凡是文件都进这里。
    /// 桌面上的文件通常是临时的、数量不多，不值得再细分；
    /// 需要细分的是应用。
    /// </summary>
    public static readonly CategoryDefinition Files = new()
    {
        Key = "files", Title = "文件", Accent = "green", Order = 5,
    };

    /// <summary>旧的细分文件围栏（仅用于迁移时识别和合并）。</summary>
    public static readonly CategoryDefinition Documents = new()
    {
        Key = "docs", Title = "文档资料", Accent = "violet", Order = 4,
    };

    public static readonly CategoryDefinition Folders = new()
    {
        Key = "folders", Title = "文件夹", Accent = "green", Order = 5,
    };

    public static readonly CategoryDefinition Games = new()
    {
        Key = "games", Title = "游戏娱乐", Accent = "amber", Order = 6,
    };

    public static readonly CategoryDefinition Media = new()
    {
        Key = "media", Title = "图片素材", Accent = "rose", Order = 7,
    };

    public static readonly CategoryDefinition Other = new()
    {
        Key = "other", Title = "其他", Accent = "slate", Order = 8,
    };

    public static readonly IReadOnlyList<CategoryDefinition> All = new[]
    {
        Dev, Tools, Chat, Office, Games, Files,
    };

    public static CategoryDefinition Classify(string path, bool isDirectory, string? targetPath = null)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var lowerName = name.ToLowerInvariant();
        var lowerExt = ext.ToLowerInvariant();
        var targetName = string.IsNullOrWhiteSpace(targetPath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(targetPath).ToLowerInvariant();
        var targetFull = (targetPath ?? string.Empty).ToLowerInvariant();
        var signature = lowerName + " " + targetName + " " + targetFull;

        // 文件夹、图片、文档、压缩包…… 所有"文件"统一进一个围栏。
        if (isDirectory)
        {
            return Files;
        }

        if (!ProgramExtensions.Contains(lowerExt))
        {
            return Files;
        }

        // 游戏平台的安装目录优先识别，避免被“Program Files”等通用路径干扰。
        if (targetFull.Contains("\\steam\\") || targetFull.Contains("\\steamapps\\") ||
            targetFull.Contains("\\epic games\\") || targetFull.Contains("\\wegame\\") ||
            targetFull.Contains("\\games\\") || targetFull.Contains("\\game\\") ||
            targetFull.Contains("\\ea games\\") || targetFull.Contains("\\origin games\\") ||
            targetFull.Contains("\\ubisoft\\") || targetFull.Contains("\\gog games\\") ||
            targetFull.Contains("\\riot games\\") || targetFull.Contains("\\rockstar games\\") ||
            targetFull.Contains("\\battle.net\\") || targetFull.Contains("\\blizzard\\"))
        {
            return Games;
        }

        // 剩下的都是程序：按名称 / 目标路径的关键词分到应用围栏里。
        if (ContainsAny(signature, DevKeywords))
        {
            return Dev;
        }

        if (ContainsAny(signature, GameKeywords))
        {
            return Games;
        }

        // 音乐/播放器类应用先于聊天判断：否则 "QQ音乐"、"网易云音乐" 会被 "qq"/"云" 抢走。
        if (ContainsAny(signature, PlaybackKeywords))
        {
            return Tools;
        }

        if (ContainsAny(signature, ChatKeywords))
        {
            return Chat;
        }

        if (ContainsAny(signature, OfficeKeywords))
        {
            return Office;
        }

        if (ContainsAny(signature, ToolKeywords))
        {
            return Tools;
        }

        // 程序没有命中任何关键词时归到常用工具。
        return Tools;
    }

    public static CategoryDefinition ByKey(string? key)
        => All.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)) ?? Tools;

    /// <summary>
    /// 是否是"按内容归类"的数据文件（图片、文档、音视频）。
    /// 应用快捷方式不算——用户可能故意把某个程序放在别的围栏里。
    /// </summary>
    public static bool IsDataFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        var lower = ext.ToLowerInvariant();
        return MediaExtensions.Contains(lower) || DocExtensions.Contains(lower);
    }

    /// <summary>是否是程序（快捷方式、可执行文件、脚本）。</summary>
    public static bool IsAppFile(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        return ProgramExtensions.Contains(ext.ToLowerInvariant());
    }

    /// <summary>
    /// 该分类围栏装的是"文件"还是"程序"。
    /// 文件围栏只有一个"文件"；media/docs/other/folders 是旧版本留下的细分围栏，
    /// 仍然认作文件围栏，好让迁移把它们合并掉。
    /// </summary>
    public static bool IsFileCategory(string? key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        return string.Equals(key, Files.Key, StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, Media.Key, StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, Documents.Key, StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, Folders.Key, StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, Other.Key, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(string value, IEnumerable<string> keywords)
    {
        foreach (var keyword in keywords)
        {
            if (string.IsNullOrEmpty(keyword)) continue;

            // 很短的纯英文关键词（如 isp、eda、qq、git）要求两侧不是英文字母，
            // 否则 "display" 会命中 isp、"Andromeda" 会命中 eda，把正常程序划错类。
            if (IsShortAsciiKeyword(keyword))
            {
                var index = 0;
                while ((index = value.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    var beforeOk = index == 0 || !IsAsciiLetter(value[index - 1]);
                    var end = index + keyword.Length;
                    var afterOk = end >= value.Length || !IsAsciiLetter(value[end]);
                    if (beforeOk && afterOk) return true;
                    index++;
                }

                continue;
            }

            if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsShortAsciiKeyword(string keyword)
        => keyword.Length <= 4 && keyword.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '-'));

    private static bool IsAsciiLetter(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
}
