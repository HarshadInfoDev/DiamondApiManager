using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Upload;

namespace DiamondApiManager.Desktop.Services;

/// <summary>true → Visible. ConverterParameter "invert" flips it.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter is "invert") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is Visibility.Visible;
}

/// <summary>Non-null, non-empty string, non-zero number or non-empty collection → Visible. "invert" flips.</summary>
public sealed class HasValueToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var has = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i != 0,
            ICollection c => c.Count > 0,
            _ => true
        };
        if (parameter is "invert") has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Status values → theme brush (resolved dynamically so theme switches apply).</summary>
public sealed class StatusToBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            UploadRecordStatus.Success or HistoryStatus.Success => "Success",
            UploadRecordStatus.Failed or UploadRecordStatus.Invalid or HistoryStatus.Failed => "Danger",
            UploadRecordStatus.Unknown or UploadRecordStatus.Skipped or HistoryStatus.Warning or HistoryStatus.Partial => "Warning",
            true => "Success",
            false => "Danger",
            _ => "TextMuted"
        };
        var resourceKey = Soft ? (key == "TextMuted" ? "Brush.Hover" : "Brush." + key + "Soft") : "Brush." + key;
        return System.Windows.Application.Current.TryFindResource(resourceKey) as Brush ?? Brushes.Gray;
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Enum value → friendly text with spaces ("OAuth2ClientCredentials" → "OAuth 2.0 client credentials").</summary>
public sealed class EnumTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Text(value);

    public static string Text(object? value) => value switch
    {
        null => string.Empty,
        Domain.Companies.AuthType.None => "No authentication",
        Domain.Companies.AuthType.ApiKey => "API key",
        Domain.Companies.AuthType.BearerToken => "Bearer token",
        Domain.Companies.AuthType.Basic => "Username and password (Basic)",
        Domain.Companies.AuthType.OAuth2ClientCredentials => "OAuth 2.0 client credentials",
        Domain.Companies.PaginationMode.None => "No pagination (one request)",
        Domain.Companies.PaginationMode.PageNumber => "Page number + page size",
        Domain.Companies.PaginationMode.OffsetLimit => "Offset + limit",
        Domain.Companies.PaginationMode.NextLink => "Next link / cursor",
        Domain.Companies.PayloadMode.SingleObject => "One diamond per request",
        Domain.Companies.PayloadMode.Array => "List of diamonds (JSON array)",
        Domain.Companies.PayloadMode.Envelope => "List inside an object (envelope)",
        Domain.Companies.ApiKeyLocation.Header => "Header",
        Domain.Companies.ApiKeyLocation.QueryString => "Query parameter",
        Domain.Mapping.ValueTransform.None => "As is",
        Domain.Mapping.ValueTransform.ValueMap => "Translate values",
        HistoryCategory.GetRequest => "GET request",
        HistoryCategory.PostRequest => "POST request",
        HistoryCategory.ConnectionTest => "Connection test",
        Enum e => Spaced(e.ToString()),
        _ => value.ToString() ?? string.Empty
    };

    private static string Spaced(string s)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i]) && !char.IsUpper(s[i - 1])) sb.Append(' ');
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Binds PasswordBox.Password (which is not a dependency property) to a view-model string.</summary>
public static class PasswordBoxAssistant
{
    public static readonly DependencyProperty BoundPasswordProperty = DependencyProperty.RegisterAttached(
        "BoundPassword", typeof(string), typeof(PasswordBoxAssistant),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

    private static readonly DependencyProperty IsUpdatingProperty =
        DependencyProperty.RegisterAttached("IsUpdating", typeof(bool), typeof(PasswordBoxAssistant));

    public static string GetBoundPassword(DependencyObject d) => (string)d.GetValue(BoundPasswordProperty);
    public static void SetBoundPassword(DependencyObject d, string value) => d.SetValue(BoundPasswordProperty, value);

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box) return;
        box.PasswordChanged -= OnPasswordChanged;
        if (!(bool)box.GetValue(IsUpdatingProperty)) box.Password = e.NewValue as string ?? string.Empty;
        box.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        box.SetValue(IsUpdatingProperty, true);
        SetBoundPassword(box, box.Password);
        box.SetValue(IsUpdatingProperty, false);
    }
}
