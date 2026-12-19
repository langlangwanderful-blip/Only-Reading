using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.Storage;

namespace 只是阅读.Services
{
    /// <summary>阅读器外观设置（字号 / 主题 / 排版），持久化到 LocalSettings。</summary>
    public class ReaderSettings : INotifyPropertyChanged
    {
        public static ReaderSettings Current { get; } = new();

        private const string FontSizeKey = "ReaderFontSize";
        // 旧键 ReaderTheme 的编码为 0=日间 1=护眼 2=夜间；新版新增独立键存
        // 0=日间 1=夜间 2=跟随系统。两者语义冲突（旧 1 是护眼、新 1 是夜间），
        // 因此必须用新键，否则“夜间写 1、启动按旧编码读成护眼→日间”会丢设置。
        private const string ThemeKey = "ReaderTheme";
        private const string ThemeModeKey = "ReaderThemeMode";
        private const string AutoHideKey = "ReaderAutoHideChrome";
        private const string BottomIdleKey = "ReaderAutoHideBottomBar";
        private const string FontFamilyKey = "ReaderFontFamily";
        private const string LineSpacingKey = "ReaderLineSpacing";
        private const string TwoColumnKey = "ReaderTwoColumn";
        private const string ColumnGapKey = "ReaderColumnGap";
        private const string MarginLKey = "ReaderMarginL";
        private const string MarginTKey = "ReaderMarginT";
        private const string MarginRKey = "ReaderMarginR";
        private const string MarginBKey = "ReaderMarginB";
        private const string UseMicaKey = "UseMica";
        private const string UseAcrylicKey = "UseAcrylic";
        private const string PanelAcrylicKey = "PanelAcrylic";
        private const string ScrollModeKey = "ReaderScrollMode";
        private const string PaginationCacheDirKey = "PaginationCacheDirectory";
        private const string PendingCleanupKey = "PendingCleanupRoots";

        private double _fontSize = 22;
        /// <summary>主题模式：0=日间 1=夜间 2=跟随系统。持久化到 <see cref="ThemeModeKey"/>。
        /// 全新安装默认 2（跟随系统）；只有旧键的老用户在构造函数里按旧编码迁移。</summary>
        private int _themeMode = 2;
        private bool _autoHideChrome;
        /// <summary>闲时隐藏底栏：默认开启，与顶栏闲时隐藏互不影响。</summary>
        private bool _hideBottomBarWhenIdle = true;
        private string _fontFamily = DefaultFontFamily;
        private double _lineSpacing = 1.7;
        private bool _twoColumn = true;
        private double _columnGap = 40;
        private double _marginL = 38;
        private double _marginT = 20;
        private double _marginR = 40;
        private double _marginB = 16;
        /// <summary>窗口云母背景：默认关闭。</summary>
        private bool _useMica;
        /// <summary>悬浮层亚克力：默认关闭。</summary>
        private bool _usePanelAcrylic;
        /// <summary>滚动阅读模式：正文连续滚动，不分页翻页（默认关闭）。</summary>
        private bool _scrollMode;
        /// <summary>数据存储目录（书籍 / 缓存 / 日志统一存放）；空字符串表示使用应用本地存储。</summary>
        private string _dataDir = "";
        private readonly bool _storeAvailable;

        public const string DefaultFontFamily = "Microsoft YaHei UI";

        /// <summary>把可能被篡改/损坏的数值钳制到合法范围。
        /// Math.Clamp 对 NaN 的所有比较都为 false，会原样返回 NaN，必须单独拦截。</summary>
        private static double ClampFinite(double value, double fallback, double min, double max) =>
            double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

        private ReaderSettings()
        {
            try
            {
                var s = ApplicationData.Current.LocalSettings.Values;
                _fontSize = s.TryGetValue(FontSizeKey, out var f) && f is double fd ? fd : 22;
                // 优先读新键；只有旧键的老用户按 0=日间 1=护眼(归入日间) 2=夜间 迁移。
                // 两个键都不存在（全新安装）时保持字段初始值 2 = 跟随系统，
                // 不能像旧实现那样在缺省分支里写死 0，否则新用户会被强制成日间。
                if (s.TryGetValue(ThemeModeKey, out var tm) && tm is int tmi)
                    _themeMode = tmi;
                else if (s.TryGetValue(ThemeKey, out var t) && t is int ti)
                    _themeMode = ti == 2 ? 1 : 0;
                _autoHideChrome = s.TryGetValue(AutoHideKey, out var a) && a is bool ab && ab;
                // 闲时隐藏底栏：默认开启；未写入过该键的老用户同样按开启处理
                if (s.TryGetValue(BottomIdleKey, out var bb) && bb is bool bbb)
                    _hideBottomBarWhenIdle = bbb;
                _fontFamily = s.TryGetValue(FontFamilyKey, out var ff) && ff is string ffs && !string.IsNullOrWhiteSpace(ffs)
                    ? ffs : DefaultFontFamily;
                _lineSpacing = s.TryGetValue(LineSpacingKey, out var ls) && ls is double lsd ? lsd : 1.7;
                // 双栏排版：默认开启；显式存过关闭的用户保持单栏
                if (s.TryGetValue(TwoColumnKey, out var tc) && tc is bool tcb)
                    _twoColumn = tcb;
                _columnGap = s.TryGetValue(ColumnGapKey, out var cg) && cg is double cgd ? cgd : 40;
                _marginL = s.TryGetValue(MarginLKey, out var ml) && ml is double mld ? mld : 38;
                _marginT = s.TryGetValue(MarginTKey, out var mt) && mt is double mtd ? mtd : 20;
                _marginR = s.TryGetValue(MarginRKey, out var mr) && mr is double mrd ? mrd : 40;
                _marginB = s.TryGetValue(MarginBKey, out var mb) && mb is double mbd ? mbd : 16;
                // 窗口云母背景：默认关闭。兼容早期版本的 UseAcrylic 键
                if (s.TryGetValue(UseMicaKey, out var um) && um is bool umb)
                    _useMica = umb;
                else if (s.TryGetValue(UseAcrylicKey, out var ac) && ac is bool acb)
                    _useMica = acb; // 旧版亚克力开启同样视为“启用透明材质”
                // 悬浮层亚克力独立开关：默认关闭；与窗口云母互不影响
                if (s.TryGetValue(PanelAcrylicKey, out var pa) && pa is bool pab)
                    _usePanelAcrylic = pab;
                // 滚动阅读模式：默认关闭
                if (s.TryGetValue(ScrollModeKey, out var sm) && sm is bool smb)
                    _scrollMode = smb;
                // 数据存储目录：默认空，表示应用本地存储（沿用旧键名以保留已保存的设置）
                if (s.TryGetValue(PaginationCacheDirKey, out var pc) && pc is string pcs)
                    _dataDir = pcs;
                _storeAvailable = true;
            }
            catch
            {
                // 非打包等场景下 ApplicationData 可能不可用，退化为内存中的默认设置
                _storeAvailable = false;
            }
            // 防止设置被篡改为非法值导致分页引擎异常；NaN / Infinity 一律回退默认值
            _fontSize = ClampFinite(_fontSize, 22, 12, 40);
            // 仅保留 0=日间、1=夜间、2=跟随系统
            if (_themeMode is not (0 or 1 or 2)) _themeMode = 0;
            _lineSpacing = ClampFinite(_lineSpacing, 1.7, 1.3, 2.4);
            _columnGap = ClampFinite(_columnGap, 40, 0, 120);
            _marginL = ClampFinite(_marginL, 38, 0, 220);
            _marginT = ClampFinite(_marginT, 20, 0, 220);
            _marginR = ClampFinite(_marginR, 40, 0, 220);
            _marginB = ClampFinite(_marginB, 16, 0, 220);
        }

        public double FontSize
        {
            get => _fontSize;
            set
            {
                // fallback 必须是「合法范围内的当前值」：传 0 会让 NaN 变成 0 号字，
                // 排版会得到零高度行与极端页数（旧实现即如此）
                value = ClampFinite(value, _fontSize, 12, 40);
                if (Math.Abs(_fontSize - value) < 0.01) return;
                if (!Commit(ref _fontSize, value, FontSizeKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 主题模式：0=日间 1=夜间 2=跟随系统。独立于旧键持久化，避免编码歧义。
        /// </summary>
        public int ThemeMode
        {
            get => _themeMode;
            set
            {
                if (value is not (0 or 1 or 2)) value = 0;
                if (_themeMode == value) return;
                if (!Commit(ref _themeMode, value, ThemeModeKey)) return;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThemeIndex));
                OnPropertyChanged(nameof(FollowSystemTheme));
            }
        }

        /// <summary>是否跟随系统明暗主题。开启时正文与界面都按系统当前主题显示。</summary>
        public bool FollowSystemTheme
        {
            get => _themeMode == 2;
            set
            {
                // 关闭跟随时落到当前系统明暗对应的具体主题，避免视觉跳变
                ThemeMode = value ? 2 : (_systemIsDark ? 1 : 0);
            }
        }

        /// <summary>系统当前是否为深色主题。由 App 在 UI 线程刷新，供标题栏等即时取用。</summary>
        public bool IsSystemDark => _systemIsDark;
        private bool _systemIsDark;

        /// <summary>由 App 在系统明暗变化时调用。返回明暗是否真的发生变化。</summary>
        internal bool RefreshSystemTheme(bool isDark)
        {
            if (_systemIsDark == isDark) return false;
            _systemIsDark = isDark;
            if (_themeMode == 2)
            {
                OnPropertyChanged(nameof(ThemeIndex));
                OnPropertyChanged(nameof(IsSystemDark));
            }
            return true;
        }

        /// <summary>当前生效主题：0=日间 1=夜间。跟随系统时返回系统当前明暗。</summary>
        public int ThemeIndex
        {
            get => _themeMode == 2 ? (_systemIsDark ? 1 : 0) : _themeMode;
            set
            {
                // 兼容既有调用：直接赋值表示手动选择具体主题，并退出跟随系统
                ThemeMode = value == 1 ? 1 : 0;
            }
        }

        /// <summary>闲时自动隐藏阅读器顶栏（默认关闭）。沿用原实现：开启时折叠系统标题栏、
        /// 使用悬浮顶栏，鼠标贴顶边唤出；与底栏的闲时隐藏互不影响。</summary>
        public bool AutoHideChrome
        {
            get => _autoHideChrome;
            set
            {
                if (_autoHideChrome == value) return;
                if (!Commit(ref _autoHideChrome, value, AutoHideKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 闲时隐藏阅读器底栏（默认开启）。与 <see cref="AutoHideChrome"/> 完全独立：
        /// 两者可任意组合，互不影响。
        /// </summary>
        public bool HideBottomBarWhenIdle
        {
            get => _hideBottomBarWhenIdle;
            set
            {
                if (_hideBottomBarWhenIdle == value) return;
                if (!Commit(ref _hideBottomBarWhenIdle, value, BottomIdleKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>正文字体（字体族名称）。</summary>
        public string FontFamilyName
        {
            get => _fontFamily;
            set
            {
                if (string.IsNullOrWhiteSpace(value)) value = DefaultFontFamily;
                if (_fontFamily == value) return;
                if (!Commit(ref _fontFamily, value, FontFamilyKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>行距倍数（1.3–2.4）。</summary>
        public double LineSpacing
        {
            get => _lineSpacing;
            set
            {
                // 同上：NaN 回退到当前行距而不是 0（0 行距会让行高塌成 0）
                value = ClampFinite(value, _lineSpacing, 1.3, 2.4);
                if (Math.Abs(_lineSpacing - value) < 0.01) return;
                if (!Commit(ref _lineSpacing, value, LineSpacingKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>是否左右双栏排版。</summary>
        public bool TwoColumn
        {
            get => _twoColumn;
            set
            {
                if (_twoColumn == value) return;
                if (!Commit(ref _twoColumn, value, TwoColumnKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>双栏之间的间距（DIP）。</summary>
        public double ColumnGap
        {
            get => _columnGap;
            set
            {
                // NaN 回退到当前合法值而非 0，与 FontSize/LineSpacing 口径一致，
                // 避免异常数值把栏距静默压成 0 造成布局塌坏
                value = ClampFinite(value, _columnGap, 0, 120);
                if (Math.Abs(_columnGap - value) < 0.01) return;
                if (!Commit(ref _columnGap, value, ColumnGapKey)) return;
                OnPropertyChanged();
            }
        }

        public double MarginLeft
        {
            get => _marginL;
            set
            {
                value = ClampFinite(value, _marginL, 0, 220);
                if (Math.Abs(_marginL - value) < 0.01) return;
                if (!Commit(ref _marginL, value, MarginLKey)) return;
                OnPropertyChanged();
            }
        }

        public double MarginTop
        {
            get => _marginT;
            set
            {
                value = ClampFinite(value, _marginT, 0, 220);
                if (Math.Abs(_marginT - value) < 0.01) return;
                if (!Commit(ref _marginT, value, MarginTKey)) return;
                OnPropertyChanged();
            }
        }

        public double MarginRight
        {
            get => _marginR;
            set
            {
                value = ClampFinite(value, _marginR, 0, 220);
                if (Math.Abs(_marginR - value) < 0.01) return;
                if (!Commit(ref _marginR, value, MarginRKey)) return;
                OnPropertyChanged();
            }
        }

        public double MarginBottom
        {
            get => _marginB;
            set
            {
                value = ClampFinite(value, _marginB, 0, 220);
                if (Math.Abs(_marginB - value) < 0.01) return;
                if (!Commit(ref _marginB, value, MarginBKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 窗口背景是否使用云母（Mica）半透明材质（默认关闭）；
        /// 同时作用于书架页与阅读页背景。关闭时窗口使用不透明纯色背景。
        /// 与悬浮层亚克力开关 <see cref="UsePanelAcrylic"/> 相互独立。
        /// </summary>
        public bool UseMica
        {
            get => _useMica;
            set
            {
                if (_useMica == value) return;
                if (!Commit(ref _useMica, value, UseMicaKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 悬浮层是否使用应用内亚克力半透明材质（默认关闭）；
        /// 作用于阅读器顶 / 底栏、设置卡片、目录面板。关闭时这些悬浮层使用
        /// 不透明系统基面色。与窗口背景云母开关 <see cref="UseMica"/> 相互独立。
        /// </summary>
        public bool UsePanelAcrylic
        {
            get => _usePanelAcrylic;
            set
            {
                if (_usePanelAcrylic == value) return;
                if (!Commit(ref _usePanelAcrylic, value, PanelAcrylicKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 是否使用滚动阅读模式（默认关闭）。开启后正文连续滚动、不再分页翻页，
        /// 双栏排版在该模式下自动禁用（单栏）。与字号 / 主题 / 边距等设置相互独立。
        /// </summary>
        public bool ScrollMode
        {
            get => _scrollMode;
            set
            {
                if (_scrollMode == value) return;
                if (!Commit(ref _scrollMode, value, ScrollModeKey)) return;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 数据存储目录（绝对路径）；空字符串表示使用应用本地存储。
        /// 导入的书籍、书库元数据、分页缓存与日志都统一存放在该目录下。
        /// </summary>
        public string DataDirectory
        {
            get => _dataDir;
            set
            {
                var normalized = value?.Trim() ?? "";
                if (_dataDir == normalized) return;
                var previous = _dataDir;
                _dataDir = normalized;
                // 持久化失败时恢复原值：数据目录迁移必须先确保设置已保存，
                // 否则重启后会回到旧目录，而旧数据可能已被清理。
                if (!TryPersist(PaginationCacheDirKey, normalized))
                {
                    _dataDir = previous;
                    return;
                }
                // 「赋值没抛异常」不等于设置已落盘：必须回读持久存储确认。
                // 原先只验证内存字段，回读恒真，迁移后仍可能重启回旧目录。
                bool persistedOk;
                try
                {
                    var persisted = ApplicationData.Current.LocalSettings.Values
                        .TryGetValue(PaginationCacheDirKey, out var v) ? v as string : null;
                    persistedOk = string.Equals(persisted, normalized, StringComparison.Ordinal);
                    if (!persistedOk)
                    {
                        App.Trace($"settings persist '{PaginationCacheDirKey}' readback mismatch: " +
                                  $"'{persisted ?? "<null>"}' != '{normalized}'");
                    }
                }
                catch (Exception ex)
                {
                    persistedOk = false;
                    App.Trace($"settings persist '{PaginationCacheDirKey}' readback failed: " +
                              $"{ex.GetType().Name}: {ex.Message}");
                }
                if (!persistedOk)
                {
                    // 只把内存改回旧值还不够：持久存储里可能已经是新值，重启后
                    // 会打开一个与本次会话不同的目录（旧数据可能已被清理）。
                    // 必须把持久值也写回旧值；回滚本身失败只能留痕，不能抛。
                    if (!TryPersist(PaginationCacheDirKey, previous))
                    {
                        App.Trace($"settings rollback '{PaginationCacheDirKey}' failed; " +
                                  $"persisted value may still be '{normalized}'");
                    }
                    _dataDir = previous;
                    return;
                }
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 迁移后待清理的旧数据根目录（换行分隔）。迁移完成时旧目录里仍被阅读器占用的
        /// 书籍文件无法删除，记在这里，下次启动（句柄已释放）再重试清理。
        /// </summary>
        public string PendingCleanupRoots
        {
            get
            {
                if (!_storeAvailable) return "";
                try
                {
                    return ApplicationData.Current.LocalSettings.Values.TryGetValue(PendingCleanupKey, out var v)
                           && v is string s ? s : "";
                }
                catch { return ""; }
            }
            set
            {
                if (!_storeAvailable) return;
                try
                {
                    if (string.IsNullOrEmpty(value))
                        ApplicationData.Current.LocalSettings.Values.Remove(PendingCleanupKey);
                    else
                        ApplicationData.Current.LocalSettings.Values[PendingCleanupKey] = value;
                }
                catch (Exception ex)
                {
                    // 这是「待清理旧数据根目录」的唯一持久记录：写失败必须留痕，
                    // 否则旧目录（可能含整库副本）永不被清理且没有任何提示。
                    App.Trace($"settings persist '{PendingCleanupKey}' failed: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }
            }
        }

        /// <summary>依据当前设置构造书页排版参数。</summary>
        public BookStyle ToBookStyle() => new(FontSize, FontFamilyName, LineSpacing);

        /// <summary>先确认设置真的写入持久存储，再改内存字段：写盘失败时保持旧值，
        /// 避免「本次会话生效、重启后悄悄回退」并留下与新 layoutKey 不匹配的缓存。</summary>
        private bool Commit<T>(ref T field, T value, string key)
        {
            // 非打包场景没有 LocalSettings：纯内存设置允许直接修改；
            // 但 TryPersist 必须返回 false，让 DataDirectory 迁移的回读验证
            // 能识别「设置从未落盘」，否则会误删旧数据目录造成整库丢失。
            if (!_storeAvailable) { field = value; return true; }
            if (!TryPersist(key, value!)) return false;
            field = value;
            return true;
        }

        private bool TryPersist(string key, object value)
        {
            if (!_storeAvailable) return false;
            try
            {
                ApplicationData.Current.LocalSettings.Values[key] = value;
                return true;
            }
            catch (Exception ex)
            {
                // 值本身无法写入（LocalSettings 有 8KB/项上限，书签多时会超）：
                // 至少留下线索，否则表现为「设置改了下次启动又变回去」
                App.Trace($"settings persist '{key}' failed: " +
                          $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                return false;
            }
        }

        public (string Background, string Foreground) GetThemeColors() => ThemeIndex switch
        {
            1 => ("#FF1C1C1E", "#FFA8A8A8"),
            _ => ("#FFFBF9F5", "#FF26221C"),
        };

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
