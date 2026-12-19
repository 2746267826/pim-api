namespace Pim.Core.Storage;

/// <summary>
/// 永久清理已登记的 AI 调用附件。调用方在移除图片、音频及日志行之前传入本次
/// 清理的完整日志集合。其他业务仍引用的对象继续保留，无法核实清理结果时抛出领域错误。
/// </summary>
public interface IPermanentFileAttachmentStore
{
    /// <summary>核实当前引用、来源能力和原件，供调用方在进入不可恢复阶段前检查全部附件。</summary>
    Task ValidatePurgeAsync(
        Guid userId,
        FileAttachmentRef reference,
        IReadOnlyCollection<Guid> purgingLogIds,
        CancellationToken ct = default);

    Task PurgeAsync(
        Guid userId,
        FileAttachmentRef reference,
        IReadOnlyCollection<Guid> purgingLogIds,
        CancellationToken ct = default);
}
