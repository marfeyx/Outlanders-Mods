using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace OutlandersMultiplayer.Mod.Game;

internal sealed class NativeEntityQuery
{
    private readonly MethodInfo _create;
    private readonly MethodInfo _toArray;
    private readonly PropertyInfo _allocator;
    private readonly MethodInfo _disposeQuery;
    private readonly MethodInfo _disposeArray;
    private readonly PropertyInfo _length;
    private readonly PropertyInfo _item;
    private readonly Array _components;

    internal NativeEntityQuery(Type managerType, params Type[] componentTypes)
    {
        var instance = OutlandersGameApi.Instance;
        var @static = OutlandersGameApi.Static;
        var component = managerType.Assembly.GetType("Unity.Entities.ComponentType", throwOnError: true)!;
        _create = OutlandersGameApi.RequireMethod(managerType, "CreateEntityQuery", instance, component.MakeArrayType());
        var query = _create.ReturnType;
        _toArray = query.GetMethods(instance).Single(method => method.Name == "ToEntityArray" && method.GetParameters().Length == 1);
        _allocator = OutlandersGameApi.RequireProperty(_toArray.GetParameters()[0].ParameterType.DeclaringType!, "Temp", @static);
        _disposeQuery = OutlandersGameApi.RequireMethod(query, "Dispose", instance);
        var array = _toArray.ReturnType;
        _disposeArray = OutlandersGameApi.RequireMethod(array, "Dispose", instance);
        _length = OutlandersGameApi.RequireProperty(array, "Length", instance);
        _item = OutlandersGameApi.RequireProperty(array, "Item", instance);

        var interop = Type.GetType("Il2CppInterop.Runtime.Il2CppType, Il2CppInterop.Runtime", throwOnError: true)!;
        var nativeType = OutlandersGameApi.RequireMethod(interop, "From", @static, typeof(Type));
        var readOnly = OutlandersGameApi.RequireMethod(component, "ReadOnly", @static, nativeType.ReturnType);
        _components = Array.CreateInstance(component, componentTypes.Length);
        for (var i = 0; i < componentTypes.Length; i++)
        {
            var native = nativeType.Invoke(null, new object[] { componentTypes[i] });
            _components.SetValue(readOnly.Invoke(null, new[] { native }), i);
        }
    }

    // Enumerate on the game thread and finish the enumeration within this frame.
    internal IEnumerable<object> Read(object manager)
    {
        // Both the query and its temporary entity array are owned here.
        var query = _create.Invoke(manager, new object[] { _components })!;
        try
        {
            var entities = _toArray.Invoke(query, new[] { _allocator.GetValue(null) })!;
            try
            {
                var count = (int)_length.GetValue(entities)!;
                for (var i = 0; i < count; i++)
                    yield return _item.GetValue(entities, new object[] { i })!;
            }
            finally { _disposeArray.Invoke(entities, null); }
        }
        finally { _disposeQuery.Invoke(query, null); }
    }
}
