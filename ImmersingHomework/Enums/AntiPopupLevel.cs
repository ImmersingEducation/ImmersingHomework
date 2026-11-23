namespace ImmersingHomework.Enums;

/// <summary>
/// 反弹窗拦截档位。档位越高，越难被弹窗拦截工具识别，副作用也越大。
/// </summary>
public enum AntiPopupLevel
{
    /// <summary>不启用任何伪装。</summary>
    Off = 0,

    /// <summary>随机化原生窗口标题，并阻止标题在显示后被改回真实值。</summary>
    Basic = 1,

    /// <summary>在基础档之上，让窗口内容对截屏 / 录屏不可见（WDA）。</summary>
    Enhanced = 2,

    /// <summary>在进阶档之上，以随机文件名的副本进程运行。</summary>
    Maximum = 3
}
