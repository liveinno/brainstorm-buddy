using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Tools.Impl;

// Only paths expressed by host code in SelfConfigSafeSettings reach this class. Never resolve model-supplied property names.
internal sealed class SafeConfigField
{
    private readonly PropertyInfo[] _path;
    private SafeConfigField(PropertyInfo[] path) => _path = path;

    internal static SafeConfigField For<T>(Expression<Func<AppConfig, T>> accessor)
    {
        var path = new Stack<PropertyInfo>();
        Expression? part = accessor.Body;
        while (part is MemberExpression { Member: PropertyInfo property } member)
        {
            path.Push(property);
            part = member.Expression;
        }
        if (part != accessor.Parameters[0] || path.Count < 2 || !path.Last().CanWrite)
            throw new ArgumentException("Expected an editable AppConfig property.", nameof(accessor));
        return new(path.ToArray());
    }

    private object Parent(AppConfig config)
    {
        object current = config;
        for (var i = 0; i < _path.Length - 1; i++)
            current = _path[i].GetValue(current) ?? throw new InvalidOperationException($"Missing {_path[i].Name} configuration");
        return current;
    }

    internal object? Get(AppConfig config) => _path[^1].GetValue(Parent(config));
    internal void Set(AppConfig config, object? value) => _path[^1].SetValue(Parent(config), value);

    // Merge the requested leaf into the saved document, preserving unrelated unsaved UI edits and unknown JSON members.
    internal void Set(JsonObject config, object? value)
    {
        for (var i = 0; i < _path.Length - 1; i++)
        {
            var name = _path[i].Name;
            if (config[name] is null) config[name] = new JsonObject();
            config = config[name] as JsonObject ?? throw new InvalidDataException($"Invalid {name} section");
        }
        config[_path[^1].Name] = JsonValue.Create(value);
    }
}
