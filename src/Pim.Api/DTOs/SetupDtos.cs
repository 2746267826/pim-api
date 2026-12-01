using System.ComponentModel.DataAnnotations;

namespace Pim.Api.DTOs;

/// <summary>
/// 公开初始化状态（Q01 / e377）：除这个布尔值外不向未登录方暴露任何用户存在性信息。
/// 刻意保持裸对象（不套 ApiResponse 信封），让响应体只有 <c>needsSetup</c> 一个字段。
/// </summary>
public record SetupStatusResponse(bool NeedsSetup);

/// <summary>
/// 首次管理员初始化输入（Q01 / e377）：token、用户名、密码。
/// 运行期校验统一走 <c>FirstAdminSetupService</c>，失败文案固定为「token 或参数无效」。
/// </summary>
public record SetupInitializeRequest(
    [property: Required][property: MaxLength(128)] string Token,
    [property: Required][property: MaxLength(50)] string Username,
    [property: Required][property: MinLength(8)][property: MaxLength(100)] string Password
);
