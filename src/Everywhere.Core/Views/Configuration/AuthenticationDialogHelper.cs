using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Everywhere.Authentication;
using Everywhere.Common;
using Everywhere.Configuration;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Shared UI interaction helpers for signing in, reauthorizing, and signing out of external
/// <see cref="IAuthenticationProvider"/> accounts with consistent toast feedback and reference confirmation.
/// </summary>
internal static class AuthenticationDialogHelper
{
    /// <summary>
    /// Runs interactive sign-in on <paramref name="provider"/> and reports completion or failure via toast.
    /// </summary>
    public static Task<AuthenticationAccountInfo?> SignInAsync(
        IAuthenticationProvider provider,
        CancellationToken cancellationToken = default) =>
        RunInteractiveAuthAsync(provider.SignInAsync, cancellationToken);

    /// <summary>
    /// Runs interactive reauthorization for <paramref name="accountId"/> on <paramref name="provider"/>.
    /// </summary>
    public static Task<AuthenticationAccountInfo?> ReauthorizeAsync(
        IAuthenticationProvider provider,
        string accountId,
        CancellationToken cancellationToken = default) =>
        RunInteractiveAuthAsync(ct => provider.ReauthorizeAsync(accountId, ct), cancellationToken);

    private static async Task<AuthenticationAccountInfo?> RunInteractiveAuthAsync(
        Func<CancellationToken, Task<AuthenticationAccountInfo?>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            var account = await action(cancellationToken).ConfigureAwait(true);
            if (account is not null)
            {
                ToastManager.Success(LocaleKey.Authentication_SignIn_Completed.I18N().Format(account.DisplayName));
            }

            return account;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ToastManager.Warning(LocaleKey.Authentication_SignIn_Canceled.I18N());
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var handled = HandledSystemException.Handle(ex);
            ToastManager.Error(
                LocaleKey.Common_Error.I18N(),
                LocaleKey.Authentication_SignIn_Failed.I18N().Format(handled.GetFriendlyMessage()));
            return null;
        }
    }

    /// <summary>
    /// Prompts for confirmation (listing any referencing configurations) and signs out <paramref name="account"/>.
    /// </summary>
    public static async Task<bool> ConfirmAndSignOutAsync(
        Control owner,
        IAuthenticationProvider provider,
        AuthenticationAccountInfo account,
        Settings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var references = settings.FindExternalAccountReferences(provider.Id, account.Id);
        var displayName = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Id : account.DisplayName;

        object content = references.Count == 0
            ? LocaleKey.ManageAccountsForm_SignOut_Dialog_Message.I18N().Format(displayName)
            : CreateSignOutConfirmationContent(owner, displayName, references);
        var title = references.Count == 0
            ? LocaleKey.ManageAccountsForm_SignOut_Dialog_Header.I18N()
            : LocaleKey.Common_Warning.I18N();

        var result = await DialogManager
            .CreateDialog(content, title, TopLevel.GetTopLevel(owner))
            .WithPrimaryButton(LocaleKey.ManageAccountsForm_SignOutButton_Content.I18N(), buttonStyle: ButtonStyle.Destructive)
            .WithCancelButton(LocaleKey.Common_Cancel.I18N())
            .ShowAsync(cancellationToken)
            .ConfigureAwait(true);
        if (result != DialogResult.Primary)
        {
            return false;
        }

        try
        {
            await provider.SignOutAsync(account.Id, cancellationToken).ConfigureAwait(true);
            settings.ClearExternalAccountReferences(provider.Id, account.Id);
            ToastManager.Success(LocaleKey.Authentication_SignOut_Completed.I18N().Format(displayName));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToastManager.Error(LocaleKey.Common_Error.I18N(), HandledSystemException.Handle(ex).GetFriendlyMessage());
            return false;
        }
    }

    private static Control CreateSignOutConfirmationContent(
        Control owner,
        string accountDisplayName,
        IReadOnlyList<ApiKeyReference> references)
    {
        var (headerText, footerText) = references.Count == 1 ?
            (
                LocaleKey.ManageAccountsForm_SignOutUsedByConfiguration_Dialog_Header.I18N(),
                LocaleKey.ManageAccountsForm_SignOutUsedByConfiguration_Dialog_Footer.I18N().Format(accountDisplayName)
            ) :
            (
                LocaleKey.ManageAccountsForm_SignOutUsedByConfigurations_Dialog_Header.I18N().Format(references.Count),
                LocaleKey.ManageAccountsForm_SignOutUsedByConfigurations_Dialog_Footer.I18N().Format(accountDisplayName)
            );

        var template = owner.FindResource("SignOutAccountDialogContentTemplate") as IDataTemplate
            ?? Application.Current?.FindResource("SignOutAccountDialogContentTemplate") as IDataTemplate;

        return new ContentControl
        {
            Content = new ManageAuthenticationAccountsForm.SignOutAccountDialogContent(headerText, references, footerText),
            ContentTemplate = template
        };
    }
}
