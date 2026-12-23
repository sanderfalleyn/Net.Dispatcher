using System.Collections;
using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Components.Forms;

namespace Net.Dispatcher.Forms;

/// <summary>
/// Finds the field of a form that a <see cref="ValidationError"/> is about. A form knows <c>command.Address.Street</c> as the
/// property Street of the Address object, and <c>command.Lines[0]</c> as the item "0" of the Lines object.
/// </summary>
internal static class FormFields
{
    /// <param name="model">The Request.</param>
    /// <param name="path">Such as "Title", "Address.Street" or "Lines[0].Amount".</param>
    public static FieldIdentifier Find(object model, string path)
    {
        var owner = model;
        var steps = path.Replace("[", ".[", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (var step in steps.SkipLast(1))
        {
            // A path that leads nowhere is still an error of the form, for its summary.
            if (ValueOf(owner, step) is not { } next || next.GetType().IsValueType) return new FieldIdentifier(model, path);

            owner = next;
        }

        return new FieldIdentifier(owner, steps is [.., var last] ? last.Trim('[', ']') : "");
    }

    private static object? ValueOf(object owner, string step)
    {
        if (!step.StartsWith('[')) return owner.GetType().GetProperty(step, BindingFlags.Instance | BindingFlags.Public)?.GetValue(owner);

        return owner is IList list && int.TryParse(step.Trim('[', ']'), CultureInfo.InvariantCulture, out var index) && index >= 0 && index < list.Count
            ? list[index]
            : null;
    }
}
