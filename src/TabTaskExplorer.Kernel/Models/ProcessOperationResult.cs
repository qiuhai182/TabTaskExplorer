namespace TabTaskExplorer.Kernel.Models;

/// <summary>进程变更操作结果：调用方据此显示成功、权限不足、不支持或实例已变化。</summary>
public sealed class ProcessOperationResult
{
    /// <summary>操作是否成功。</summary>
    public bool Success { get; set; }

    /// <summary>面向用户的中文结果说明。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>系统错误码或平台错误码；没有时为 0。</summary>
    public int ErrorCode { get; set; }

    /// <summary>失败是否因为当前平台不支持该操作。</summary>
    public bool IsUnsupported { get; set; }

    /// <summary>失败是否因为权限不足。</summary>
    public bool IsAccessDenied { get; set; }

    /// <summary>创建成功结果。</summary>
    /// <param name="message">成功说明。</param>
    /// <returns>结果对象。</returns>
    public static ProcessOperationResult Ok(string message)
    {
        return new ProcessOperationResult { Success = true, Message = message };
    }

    /// <summary>创建失败结果。</summary>
    /// <param name="message">失败说明。</param>
    /// <param name="errorCode">系统错误码。</param>
    /// <param name="accessDenied">是否权限不足。</param>
    /// <returns>结果对象。</returns>
    public static ProcessOperationResult Fail(string message, int errorCode = 0, bool accessDenied = false)
    {
        return new ProcessOperationResult { Success = false, Message = message, ErrorCode = errorCode, IsAccessDenied = accessDenied };
    }

    /// <summary>创建平台不支持结果。</summary>
    /// <param name="message">不支持原因。</param>
    /// <returns>结果对象。</returns>
    public static ProcessOperationResult Unsupported(string message)
    {
        return new ProcessOperationResult { Success = false, Message = message, IsUnsupported = true };
    }
}
