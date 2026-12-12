namespace CombatSolver.Engine.Common;

internal static class BaseLibCloneConcurrency
{
    private const string BaseLibClonePatchTypeName =
        "BaseLib.Utils.ICloneableField+CloneSpireFields";
    private static readonly object Gate = new();
    private static int _loaded;
    static BaseLibCloneConcurrency()
    {
        AppDomain.CurrentDomain.AssemblyLoad += AssemblyLoaded;
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(BaseLibCloneConcurrency).Assembly);
        if (context?.IsCollectible == true)
            context.Unloading += _ => AppDomain.CurrentDomain.AssemblyLoad -= AssemblyLoaded;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) Inspect(assembly);
    }

    private static void AssemblyLoaded(object? sender, AssemblyLoadEventArgs args) => Inspect(args.LoadedAssembly);

    private static void Inspect(System.Reflection.Assembly assembly)
    {
        if (!assembly.IsDynamic && assembly.GetType(BaseLibClonePatchTypeName, throwOnError: false) != null)
        {
            Volatile.Write(ref _loaded, 1);
            AppDomain.CurrentDomain.AssemblyLoad -= AssemblyLoaded;
        }
    }

    public static bool IsRequired => Volatile.Read(ref _loaded) != 0;

    public static bool Enter()
    {
        if (!IsRequired)
            return false;
        Monitor.Enter(Gate);
        return true;
    }

    public static void Exit(bool entered)
    {
        if (entered)
            Monitor.Exit(Gate);
    }
}
