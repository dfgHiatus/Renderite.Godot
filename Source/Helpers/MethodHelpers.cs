using System.Collections.Generic;

namespace Renderite.Godot.Source.Helpers;

public static class MethodHelpers
{
    public static T ElementAtOrValue<T>(this IList<T> list, int index, T d) => list.Count > index ? list[index] : d;
}
