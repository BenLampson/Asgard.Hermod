using System.Globalization;

namespace Asgard.Hermod.ObjectStorage.UI.Controls;

/// <summary>在仓库选择器中显示名称及仓库 ACL。</summary>
public sealed class BucketChoiceLabelConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ObjectStorageBucket bucket
            ? Text.Format("StorageBucketChoiceWithAccess", bucket.Name, ObjectStoragePresentation.BucketAccess(bucket.AccessMode))
            : DependencyProperty.UnsetValue;

    /// <inheritdoc />
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
