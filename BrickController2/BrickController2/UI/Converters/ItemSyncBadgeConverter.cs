// Multi-value converter of the list rows: item + sync service + version counter -> badge text.
using System;
using System.Globalization;
using BrickController2.CreationManagement.Sharing;
using BrickController2.CreationManagement.Sync;
using Microsoft.Maui.Controls;

namespace BrickController2.UI.Converters;

/// <summary>
/// Takes the row item, the <see cref="IItemSyncService"/> and its version counter (only there so the binding
/// re-evaluates when badges change) and returns the badge text, or an empty text when sync is not active.
/// With the converter parameter <c>visible</c> it returns a bool: whether the badge has text.
/// </summary>
public class ItemSyncBadgeConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object? Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = values is [IShareable item, IItemSyncService { IsActive: true } service, ..] ? service.GetBadge(item) : string.Empty;
        return parameter is "visible" ? text.Length > 0 : text;
    }

    /// <inheritdoc />
    public object?[]? ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
