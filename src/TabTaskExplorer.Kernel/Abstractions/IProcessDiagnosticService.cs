using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>进程文件定位、内存转储与调试器启动等诊断工具；不支持的平台返回明确原因。</summary>
public interface IProcessDiagnosticService
{
    /// <summary>当前平台是否支持在文件管理器中定位可执行文件。</summary>
    bool CanOpenFileLocation { get; }

    /// <summary>当前平台是否支持创建完整内存转储。</summary>
    bool CanCreateDump { get; }

    /// <summary>当前平台是否支持附加已注册或用户选择的调试器。</summary>
    bool CanAttachDebugger { get; }

    /// <summary>在系统文件管理器中选中进程可执行文件。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="executablePath">已核对的可执行文件路径。</param>
    /// <returns>执行结果。</returns>
    ProcessOperationResult OpenFileLocation(int processId, string executablePath);

    /// <summary>创建进程完整内存转储；文件必须位于本项目 output 目录或用户明确选择的目录。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="executablePath">进程映像名称来源；无法取得路径时可为空。</param>
    /// <param name="destinationDirectory">目标目录；为空时由平台选择 output\ProcessDumps。</param>
    /// <returns>成功时消息包含转储文件完整路径。</returns>
    ProcessOperationResult CreateDump(int processId, string executablePath, string destinationDirectory);

    /// <summary>附加系统已注册调试器；没有注册调试器时返回可操作的中文原因。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="executablePath">进程映像路径，用于阻止系统关键进程与凭据进程。</param>
    /// <returns>执行结果。</returns>
    ProcessOperationResult AttachDebugger(int processId, string executablePath);
}

/// <summary>非 Windows 平台的诊断工具占位：接口一致，但不伪造转储和调试能力。</summary>
public sealed class NullProcessDiagnosticService : IProcessDiagnosticService
{
    /// <inheritdoc />
    public bool CanOpenFileLocation
    {
        get { return false; }
    }

    /// <inheritdoc />
    public bool CanCreateDump
    {
        get { return false; }
    }

    /// <inheritdoc />
    public bool CanAttachDebugger
    {
        get { return false; }
    }

    /// <inheritdoc />
    public ProcessOperationResult OpenFileLocation(int processId, string executablePath)
    {
        return ProcessOperationResult.Unsupported("当前平台暂不支持在文件管理器中定位进程文件");
    }

    /// <inheritdoc />
    public ProcessOperationResult CreateDump(int processId, string executablePath, string destinationDirectory)
    {
        return ProcessOperationResult.Unsupported("当前平台暂不支持创建进程内存转储；可使用系统调试工具生成核心转储");
    }

    /// <inheritdoc />
    public ProcessOperationResult AttachDebugger(int processId, string executablePath)
    {
        return ProcessOperationResult.Unsupported("当前平台暂不支持从本程序附加调试器；可使用系统调试工具");
    }
}
