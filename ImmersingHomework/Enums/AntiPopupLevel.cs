namespace ImmersingHomework.Enums;

/// <summary>
/// 反弹窗拦截档位。档位越高，越难被弹窗拦截工具识别，副作用也越大。
/// </summary>
public enum AntiPopupLevel
{
    /// <summary>不启用任何伪装。</summary>
    Off = 0,

    /// <summary>随机化托管与原生窗口标题，并阻止标题在显示后被改回真实值。</summary>
    Basic = 1,

    /// <summary>
    /// 在基础档之上，让窗口内容对截屏 / 录屏不可见（WDA）；外部关闭窗口时在关闭的瞬间
    /// 立刻重开，并拦截隐藏、最小化、压到底层和移出屏幕等强制关窗动作。
    /// </summary>
    Enhanced = 2,

    /// <summary>在进阶档之上，以随机文件名的副本进程运行，并把窗口伪装成工具窗口。</summary>
    Maximum = 3
}
