using Xunit;

namespace Pim.UnitTests.Api;

/// <summary>
/// 会话串行化的**形状护栏**（不是行为证明）。
///
/// <para>
/// 背景：注册流程曾经分两次提交——先写用户行，再写 refresh token。Q01 起公开注册
/// 已移除，但首次管理员初始化同样必须把「用户行」与「bootstrap token 消费」放进
/// 同一个事务；拆开会出现"管理员已建、token 仍可用"或反向的中间状态。
/// </para>
/// <para>
/// 修法是 advisory lock + 让两条写入走**同一个 <c>SaveChangesAsync</c>**（EF 会把多条
/// 改动包进一个事务）。窗口因此从"极小"变成"不存在"，这是结构性保证，
/// 所以这里不能用行为用例去证伪"窗口不存在"——改成盯住这个结构本身：
/// 一旦有人把初始化写入重新拆成两次，本用例立刻转红。
/// </para>
/// <para>
/// 诚实标注：源码结构断言只能证明**形状**，不能替代行为验证。它在这里的作用是
/// 防止回归，而不是证明并发正确性（并发正确性由 <see cref="AuthSessionRaceRealDbTests"/>
/// 在真实 PostgreSQL 上验证）。
/// </para>
/// </summary>
public sealed class AuthSessionSerializationInvariantTests
{
    [Fact]
    public void FirstAdminSetup_MustCreateUserAndConsumeTokenInTheSameCommit()
    {
        var source = File.ReadAllText(
            FindRepoFile("src/Pim.Infrastructure/Auth/FirstAdminSetupService.cs"));

        var lockStart = source.IndexOf("AdvisoryLock.RunAsync", StringComparison.Ordinal);
        Assert.True(lockStart >= 0, "首次管理员初始化不再使用 advisory lock 串行化");

        var handler = source[lockStart..];
        var userAdd = handler.IndexOf("db.Users.Add(user)", StringComparison.Ordinal);
        var tokenConsume = handler.IndexOf("ConsumedAt = committedAt", StringComparison.Ordinal);
        var firstSave = handler.IndexOf("SaveChangesAsync", StringComparison.Ordinal);
        var secondSave = handler.IndexOf("SaveChangesAsync", firstSave + 1, StringComparison.Ordinal);

        Assert.True(userAdd >= 0, "初始化流程里找不到用户行写入");
        Assert.True(tokenConsume >= 0, "初始化流程里找不到 bootstrap token 消费");
        Assert.True(firstSave >= 0, "初始化流程里找不到 SaveChangesAsync");
        Assert.True(
            userAdd < firstSave && tokenConsume < firstSave,
            "首次管理员的用户行与 bootstrap token 消费必须在**同一次** SaveChangesAsync 里提交。");
        Assert.True(
            secondSave < 0,
            "初始化流程出现了第二次 SaveChangesAsync：建号与 token 消费被拆开，会产生中间状态。");
    }

    /// <summary>从测试输出目录向上找到仓库根（含 Pim.sln）。</summary>
    private static string FindRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Pim.sln")))
                return Path.Combine(directory.FullName, relativePath);
            directory = directory.Parent;
        }

        throw new InvalidOperationException($"未能从 {AppContext.BaseDirectory} 向上找到含 Pim.sln 的仓库根");
    }
}
