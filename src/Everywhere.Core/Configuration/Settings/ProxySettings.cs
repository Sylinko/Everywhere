using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Everywhere.Configuration;

/// <summary>
/// Controls how Everywhere routes outbound HTTP/HTTPS network requests through a proxy.
/// </summary>
public enum ProxyMode
{
    /// <summary>
    /// Bypass all proxies and connect directly.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.ProxyMode_None)]
    None,

    /// <summary>
    /// Use the operating system's detected HTTP proxy settings.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.ProxyMode_System)]
    System,

    /// <summary>
    /// Route traffic through a user-configured HTTP, HTTPS, or SOCKS5 proxy endpoint.
    /// </summary>
    [DynamicLocaleKey(LocaleKey.ProxyMode_Custom)]
    Custom
}

[GeneratedSettingsItems]
public sealed partial class ProxySettings(IServiceProvider serviceProvider) : SettingsBase(serviceProvider)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomMode))]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_Mode_Header,
        LocaleKey.ProxySettings_Mode_Description)]
    [SettingsItem(Classes = ["Segmented"], Group = "_")]
    public partial ProxyMode Mode { get; set; } = ProxyMode.System;

    [JsonIgnore]
    [SettingsItemIgnore]
    public bool IsCustomMode => Mode == ProxyMode.Custom;

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_Endpoint_Header,
        LocaleKey.ProxySettings_Endpoint_Description)]
    [SettingsStringItem(PlaceholderText = "http://127.0.0.1:7890", IsVisibleBindingPath = nameof(IsCustomMode), Group = "_")]
    public partial string? Endpoint { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_BypassOnLocal_Header,
        LocaleKey.ProxySettings_BypassOnLocal_Description)]
    [SettingsItem(IsVisibleBindingPath = nameof(IsCustomMode), Group = "_")]
    public partial bool BypassOnLocal { get; set; } = true;

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_BypassList_Header,
        LocaleKey.ProxySettings_BypassList_Description)]
    [SettingsStringItem(PlaceholderText = "www.example.com", IsMultiline = true, Height = 96, IsVisibleBindingPath = nameof(IsCustomMode), Group = "_")]
    public partial string? BypassList { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_UseAuthentication_Header,
        LocaleKey.ProxySettings_UseAuthentication_Description)]
    [SettingsItem(IsVisibleBindingPath = nameof(IsCustomMode), Group = "_")]
    public partial bool UseAuthentication { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_Username_Header,
        LocaleKey.ProxySettings_Username_Description)]
    [SettingsItem(IsVisibleBindingPath = $"{nameof(IsCustomMode)} && {nameof(UseAuthentication)}", Group = "_")]
    public partial string? Username { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.ProxySettings_Password_Header,
        LocaleKey.ProxySettings_Password_Description)]
    [SettingsStringItem(IsPassword = true, IsVisibleBindingPath = $"{nameof(IsCustomMode)} && {nameof(UseAuthentication)}", Group = "_")]
    public partial string? Password { get; set; }
}
