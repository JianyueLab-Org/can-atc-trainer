using System.Reflection;
using System.Runtime.Loader;

namespace AtcTrainer.Core.Plugins;

/// <summary>每个插件一个可回收的加载上下文。主程序已有的程序集（AtcTrainer.Core、Avalonia 等）共用主程序那份，否则接口类型对不上。</summary>
internal sealed class PluginLoadContext(string entryPath) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(entryPath), isCollectible: true)
{
    private readonly AssemblyDependencyResolver _resolver = new(entryPath);

    protected override Assembly? Load(AssemblyName name)
    {
        if (Default.Assemblies.FirstOrDefault(a => a.GetName().Name == name.Name) is { } shared) return shared;
        return _resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string name) =>
        _resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
}
