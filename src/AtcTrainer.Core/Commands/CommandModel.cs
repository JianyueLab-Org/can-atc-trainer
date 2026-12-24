using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Commands;

public sealed record CommandResult(bool Ok, string Message)
{
    public static CommandResult Success(string message) => new(true, message);
    public static CommandResult Fail(string message) => new(false, message);
}

/// <param name="Aircraft">目标机；全局指令为 null。</param>
/// <param name="Args">指令名之后按空白分开、已转大写的参数。</param>
public sealed record CommandContext(SimEngine Sim, Aircraft? Aircraft, IReadOnlyList<string> Args, string RawArgs);

/// <summary>一条指令。按钮、命令行、频率文字和插件都走这里。</summary>
/// <param name="Names">第一个是正式名，其余是别名，全大写。</param>
/// <param name="Usage">如 “FH 090”。</param>
/// <param name="Global">不需要目标机（PAUSE、RATE 等）。</param>
/// <param name="Delayable">是否受机组反应延迟影响。</param>
/// <param name="Validate">延迟执行前先检查参数，返回错误文字或 null；为 null 则不预检。</param>
public sealed record Command(IReadOnlyList<string> Names, string Usage, string Description,
    Func<CommandContext, CommandResult> Execute, bool Global = false, bool Delayable = false,
    Func<CommandContext, string?>? Validate = null, string Category = "其他");
