using System.Reflection;
using PredatorGuard.Shared;

namespace PredatorGuard.Animations;

/// <summary>Находит все классы-наследники <see cref="KeyboardAnimation"/> в сборке (ничего регистрировать вручную не нужно).</summary>
public static class AnimationRegistry
{
    private static readonly Lazy<Dictionary<string, Type>> Types = new(Discover);

    private static Dictionary<string, Type> Discover()
    {
        var result = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in Assembly.GetExecutingAssembly().GetTypes())
        {
            if (type.IsAbstract || !type.IsSubclassOf(typeof(KeyboardAnimation)) || type.GetConstructor(Type.EmptyTypes) is null)
                continue;

            try
            {
                var instance = (KeyboardAnimation)Activator.CreateInstance(type)!;
                if (!string.IsNullOrWhiteSpace(instance.Name))
                    result[instance.Name] = type;
            }
            catch (Exception ex)
            {
                Log.Warn($"Анимация {type.Name} не загружена: {ex.Message}");
            }
        }
        return result;
    }

    public static KeyboardAnimation? Create(string name) =>
        Types.Value.TryGetValue(name ?? "", out var type) ? (KeyboardAnimation)Activator.CreateInstance(type)! : null;

    public static List<AnimationInfoDto> Describe() =>
        Types.Value.Values
            .Select(t => (KeyboardAnimation)Activator.CreateInstance(t)!)
            .OrderBy(a => a.Title)
            .Select(a => new AnimationInfoDto
            {
                Name = a.Name,
                Title = a.Title,
                Description = a.Description,
                Parameters = new Dictionary<string, string>(a.DefaultParameters),
            })
            .ToList();
}
