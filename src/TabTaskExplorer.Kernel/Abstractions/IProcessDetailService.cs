using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>
/// 进程详情与调节服务：按需查询单个进程的详情，按需设置优先级与 CPU 亲和性。
/// Windows、Linux、macOS 各自在适配层给出有效实现（WindowsProcessDetailService / LinuxProcessDetailService / MacOSProcessDetailService）。
/// </summary>
public interface IProcessDetailService
{
    /// <summary>当前平台是否支持详情查询与调节。</summary>
    bool IsSupported { get; }

    /// <summary>
    /// 查询指定进程的详情。
    /// </summary>
    /// <param name="processId">进程编号。</param>
    /// <returns>详情对象；进程不存在或平台不支持时返回 null。</returns>
    ProcessDetail? GetDetail(int processId);

    /// <summary>按需读取已加载模块；默认返回明确不支持，避免普通详情查询承担模块枚举成本。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="modules">模块完整路径；部分读取失败时仍返回已获得的模块。</param>
    /// <param name="message">失败、部分成功或不支持的中文说明。</param>
    /// <returns>至少读取到一个模块返回 true。</returns>
    bool TryGetModules(int processId, out IReadOnlyList<string> modules, out string message)
    {
        modules = System.Array.Empty<string>();
        message = "当前平台不支持读取进程模块";
        return false;
    }

    /// <summary>
    /// 设置指定进程的优先级级别。
    /// </summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="level">目标优先级级别。</param>
    /// <returns>设置成功返回 true，失败返回 false。</returns>
    bool SetPriorityLevel(int processId, ProcessPriorityLevel level);

    /// <summary>
    /// 设置指定进程的 CPU 亲和性位掩码（第 n 位代表第 n 个处理器）。
    /// </summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="affinityMask">亲和性位掩码。</param>
    /// <returns>设置成功返回 true，失败返回 false。</returns>
    bool SetProcessorAffinity(int processId, long affinityMask);
}
