namespace AtcTrainer.Core.Commands;

public sealed class CommandRegistry
{
    private readonly Dictionary<string, Command> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Command> _all = [];
    public IReadOnlyList<Command> All => _all;

    public void Add(Command command)
    {
        foreach (var name in command.Names)
            if (_byName.ContainsKey(name)) throw new ArgumentException(L.F($"指令 {name} 已存在。"));
        foreach (var name in command.Names) _byName[name] = command;
        _all.Add(command);
    }

    public void Remove(Command command)
    {
        if (!_all.Remove(command)) return;
        foreach (var name in command.Names) _byName.Remove(name);
    }

    public Command? Find(string name) => _byName.GetValueOrDefault(name);
}
