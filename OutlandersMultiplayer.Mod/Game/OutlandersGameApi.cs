using System;
using System.Linq;
using System.Reflection;

namespace OutlandersMultiplayer.Mod.Game;

internal static class OutlandersGameApi
{
    internal const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    internal const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

    internal static Assembly? GameAssembly => AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(assembly => assembly.GetName().Name == "Assembly-CSharp");

    internal static Type? FindType(Assembly game, string name) => game.GetType("Il2Cpp." + name) ?? game.GetType(name);

    internal static Type RequireType(Assembly game, string name) =>
        FindType(game, name) ?? throw new TypeLoadException("Outlanders type is unavailable: " + name);

    internal static object? Singleton(Type type)
    {
        var exists = type.GetMethod("HasInstance", Static, null, Type.EmptyTypes, null);
        if (exists?.Invoke(null, null) is false) return null;
        return type.GetProperty("Instance", Static)?.GetValue(null)
            ?? type.GetProperty("instance", Static)?.GetValue(null)
            ?? type.GetField("instance", Static)?.GetValue(null);
    }

    internal static PropertyInfo RequireProperty(Type type, string name, BindingFlags binding) =>
        type.GetProperty(name, binding) ?? throw new MissingMemberException(type.FullName, name);

    internal static MethodInfo RequireMethod(Type type, string name, BindingFlags binding, params Type[] arguments) =>
        type.GetMethod(name, binding, null, arguments, null) ?? throw new MissingMethodException(type.FullName, name);

    internal static string ErrorMessage(Exception error) =>
        error is TargetInvocationException { InnerException: { } inner } ? inner.Message : error.Message;
}
