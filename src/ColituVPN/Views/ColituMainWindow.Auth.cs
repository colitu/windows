using System.Net.Mail;
using System.Windows.Controls;
using v2rayN.Services;

namespace v2rayN.Views;

public partial class ColituMainWindow
{
    private const int MinPasswordLength = 10;

    /// <summary>Sign-in steps, as on colitu.com/login: pick a method first, then its form.</summary>
    private enum AuthStep { Choose, Password, Code }

    private AuthStep _authStep = AuthStep.Choose;
    private bool _registerMode;
    private bool _passwordVisible;
    private bool _authBusy;
    private bool _browserWaiting;
    private bool _signInCodeSent;
    private string _signInCodeEmail = "";

    private void ShowAuth()
    {
        _refresh.Stop();
        HidePaused();
        // Signed out: an auto-connect the kill switch was holding the internet for won't come.
        _ = _vpn.ReleaseHeldKillSwitchAsync("signed out");
        ShowView(AuthView);
        PasswordBox.Clear();
        PasswordPlainBox.Clear();
        PasswordRepeatBox.Clear();
        SignInCodeBox.Clear();
        HideAuthError();
        ApplyAuthMode();
        FocusAuthField();
    }

    /// <summary>Back to sign-in from another screen (MFA, reset, verification, sign-out); a sent code is not reused.</summary>
    private void ReturnToSignIn(AuthStep? step = null)
    {
        _registerMode = false;
        if (step != null)
        {
            _authStep = step.Value;
        }
        _signInCodeSent = false;
        ShowAuth();
    }

    private void SetAuthStep(AuthStep step, bool register = false)
    {
        if (_authBusy)
        {
            return;
        }
        _authStep = step;
        _registerMode = register;
        HideAuthError();
        ApplyAuthMode();
        if (IsLoaded)
        {
            FadeIn(AuthBody, 8);
        }
        FocusAuthField();
    }

    private void FocusAuthField()
    {
        Control? target = _registerMode
            ? EmailBox
            : _authStep switch
            {
                AuthStep.Password => string.IsNullOrWhiteSpace(EmailBox.Text) ? EmailBox : _passwordVisible ? PasswordPlainBox : PasswordBox,
                AuthStep.Code => _signInCodeSent ? SignInCodeBox : EmailBox,
                _ => null
            };
        if (target != null)
        {
            Dispatcher.BeginInvoke(() => target.Focus(), DispatcherPriority.Input);
        }
    }

    private void CodeMethod_Click(object sender, RoutedEventArgs e)
    {
        _signInCodeSent = false;
        SignInCodeBox.Clear();
        SetAuthStep(AuthStep.Code);
    }

    private void PasswordMethod_Click(object sender, RoutedEventArgs e) => SetAuthStep(AuthStep.Password);

    private void AuthBack_Click(object sender, RoutedEventArgs e) => SetAuthStep(AuthStep.Choose);

    /// <summary>"New to Colitu? Create a free account" / "Already have an account? Sign in".</summary>
    private void AuthSwitch_Click(object sender, RoutedEventArgs e) => SetAuthStep(AuthStep.Choose, register: !_registerMode);

    private void CodeChangeEmail_Click(object sender, RoutedEventArgs e) => CodeMethod_Click(sender, e);

    private async void CodeResend_Click(object sender, RoutedEventArgs e) => await SendSignInCodeAsync();

    private static Visibility AuthVisible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ApplyAuthMode()
    {
        if (AuthBody == null)
        {
            return;
        }
        var register = _registerMode;
        var choose = !register && _authStep == AuthStep.Choose;
        var password = !register && _authStep == AuthStep.Password;
        var code = !register && _authStep == AuthStep.Code;
        var form = register && !_browserWaiting;

        AuthTitle.Visibility = AuthVisible(register);
        AuthBody.Margin = new Thickness(0, register ? 22 : 40, 0, 0);
        BrowserSignInPanel.Visibility = AuthVisible(register || choose);
        BrowserSignInButtons.Visibility = AuthVisible(!_browserWaiting);
        BrowserSignInWaiting.Visibility = AuthVisible(_browserWaiting);
        AuthMethodButtons.Visibility = AuthVisible(choose && !_browserWaiting);
        AuthOrDivider.Visibility = AuthVisible(form);
        AuthBackButton.Visibility = AuthVisible(password || code);
        AuthBackText.Text = (Loc.I.IsRightToLeft ? "→ " : "← ") + Loc.I["auth.method.back"];

        AuthEmailFields.Visibility = AuthVisible(form || password || (code && !_signInCodeSent));
        RegisterEmailHint.Visibility = AuthVisible(register);
        CodeHintText.Visibility = AuthVisible(code);
        AuthPasswordFields.Visibility = AuthVisible(form || password);
        ForgotButton.Visibility = AuthVisible(password);
        RegisterFields.Visibility = AuthVisible(form);
        CodeEntryFields.Visibility = AuthVisible(code && _signInCodeSent);
        CodeSentText.Text = Loc.I.Format("reset.sent", ("email", _signInCodeEmail));

        AuthSubmitButton.Visibility = AuthVisible(form || password || code);
        AuthSubmitText.Text = Loc.I[register ? "auth.submitRegister" : code && !_signInCodeSent ? "auth.code.send" : "auth.submitLogin"];
        CodeLinks.Visibility = AuthVisible(code && _signInCodeSent);
        PasswordExtras.Visibility = AuthVisible(password);

        AuthSwitchPanel.Visibility = AuthVisible(register || choose);
        AuthSwitchText.Text = Loc.I[register ? "auth.have" : "auth.new"];
        AuthSwitchLinkText.Text = Loc.I[register ? "auth.submitLogin" : "auth.newLink"];
    }

    private void ShowPassword_Click(object sender, RoutedEventArgs e)
    {
        _passwordVisible = !_passwordVisible;
        if (_passwordVisible)
        {
            PasswordPlainBox.Text = PasswordBox.Password;
            PasswordPlainBox.Visibility = Visibility.Visible;
            PasswordBox.Visibility = Visibility.Collapsed;
            PasswordPlainBox.Focus();
            PasswordPlainBox.CaretIndex = PasswordPlainBox.Text.Length;
        }
        else
        {
            PasswordBox.Password = PasswordPlainBox.Text;
            // A hidden TextBox would keep the password in plain text for nothing.
            PasswordPlainBox.Clear();
            PasswordBox.Visibility = Visibility.Visible;
            PasswordPlainBox.Visibility = Visibility.Collapsed;
            PasswordBox.Focus();
        }
        ShowPasswordButton.Opacity = _passwordVisible ? 1 : 0.8;
    }

    private string CurrentPassword => _passwordVisible ? PasswordPlainBox.Text : PasswordBox.Password;

    private async void AuthField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SubmitAuthAsync();
        }
    }

    private async void AuthSubmit_Click(object sender, RoutedEventArgs e) => await SubmitAuthAsync();

    private async Task SubmitAuthAsync()
    {
        if (_authBusy)
        {
            return;
        }
        if (!_registerMode && _authStep == AuthStep.Code)
        {
            await (_signInCodeSent ? SignInWithCodeAsync() : SendSignInCodeAsync());
            return;
        }
        if (!_registerMode && _authStep != AuthStep.Password)
        {
            return;
        }

        var email = EmailBox.Text.Trim();
        var password = CurrentPassword;
        var error = ValidateAuth(email, password);
        if (error != null)
        {
            ShowAuthError(error);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            var result = _registerMode
                ? await _auth.RegisterAsync("", email, password, ColituReferral.NormalizeInvite(InviteBox.Text))
                : await _auth.LoginAsync(email, password);
            if (result.RequiresMfa)
            {
                PasswordBox.Clear();
                PasswordPlainBox.Clear();
                ShowMfa(result);
                return;
            }
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }

            PasswordBox.Clear();
            PasswordPlainBox.Clear();
            PasswordRepeatBox.Clear();
            InviteBox.Clear();
            if (result.RequiresEmailVerification)
            {
                ShowVerify(codeJustSent: true);
                return;
            }
            await EnterAppAsync(offline: false);
            if (result.DevicePaused != null)
            {
                await ShowPausedAsync(result.DevicePaused);
                return;
            }
            if (_registerMode && _auth.CurrentSubscription?.Active == true)
            {
                ShowToast(PlanTitle(_auth.CurrentSubscription) + " · " + PlanDetailText(_auth.CurrentSubscription));
            }
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
    }

    /// <summary>Password-free sign-in, step 1: e-mails a 6-digit code (also "send the code again").</summary>
    private async Task SendSignInCodeAsync()
    {
        if (_authBusy)
        {
            return;
        }
        var resend = _signInCodeSent;
        var email = resend ? _signInCodeEmail : EmailBox.Text.Trim();
        if (!IsEmail(email))
        {
            ShowAuthError(Loc.I["auth.err.email"]);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            await _auth.RequestSignInCodeAsync(email);
            _signInCodeEmail = email;
            _signInCodeSent = true;
            SignInCodeBox.Clear();
            ApplyAuthMode();
            if (resend)
            {
                ShowToast(Loc.I.Format("reset.sent", ("email", email)));
            }
            else
            {
                FadeIn(AuthBody, 8);
            }
            FocusAuthField();
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
    }

    /// <summary>Password-free sign-in, step 2: the code answers like a password sign-in (tokens, MFA, paused device).</summary>
    private async Task SignInWithCodeAsync()
    {
        var code = SignInCodeBox.Text.Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            ShowAuthError(Loc.I["auth.code.err"]);
            return;
        }

        SetAuthBusy(true);
        HideAuthError();
        try
        {
            var result = await _auth.SignInWithCodeAsync(_signInCodeEmail, code, ColituReferral.NormalizeInvite(InviteBox.Text));
            SignInCodeBox.Clear();
            if (result.RequiresMfa)
            {
                ShowMfa(result);
                return;
            }
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }

            // The code is used up; the address stays in the box for a later sign-in.
            _signInCodeSent = false;
            EmailBox.Text = _signInCodeEmail;
            InviteBox.Clear();
            if (result.RequiresEmailVerification)
            {
                ShowVerify(codeJustSent: true);
                return;
            }
            await EnterAppAsync(offline: false);
            if (result.DevicePaused != null)
            {
                await ShowPausedAsync(result.DevicePaused);
            }
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            SetAuthBusy(false);
        }
    }

    private string? ValidateAuth(string email, string password)
    {
        if (!IsEmail(email))
        {
            return Loc.I["auth.err.email"];
        }
        if (password.Length < MinPasswordLength && _registerMode)
        {
            return Loc.I["auth.err.password"];
        }
        if (password.Length == 0)
        {
            return Loc.I["auth.err.password"];
        }
        if (_registerMode && PasswordRepeatBox.Password != password)
        {
            return Loc.I["auth.err.mismatch"];
        }
        if (_registerMode && ColituReferral.IsInvalidInvite(InviteBox.Text))
        {
            return Loc.I["auth.err.invite"];
        }
        if (_registerMode && TermsCheck.IsChecked != true)
        {
            return Loc.I["auth.err.terms"];
        }
        return null;
    }

    private static bool IsEmail(string value)
    {
        if (value.Length is < 3 or > 254 || !value.Contains('@'))
        {
            return false;
        }
        try
        {
            return new MailAddress(value).Address == value;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void SetAuthBusy(bool busy)
    {
        _authBusy = busy;
        AuthSubmitButton.IsEnabled = !busy;
        AuthSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        EmailBox.IsEnabled = PasswordBox.IsEnabled = PasswordPlainBox.IsEnabled = PasswordRepeatBox.IsEnabled = InviteBox.IsEnabled = SignInCodeBox.IsEnabled = !busy;
        ForgotButton.IsEnabled = !busy;
        GoogleSignInButton.IsEnabled = TelegramSignInButton.IsEnabled = !busy;
        CodeMethodButton.IsEnabled = PasswordMethodButton.IsEnabled = CodeInsteadButton.IsEnabled = !busy;
        AuthBackButton.IsEnabled = AuthSwitchButton.IsEnabled = CodeChangeEmailButton.IsEnabled = CodeResendButton.IsEnabled = !busy;
    }

    private CancellationTokenSource? _browserSignInCts;

    private async void GoogleSignIn_Click(object sender, RoutedEventArgs e) => await BrowserSignInAsync(ColituBrowserSignIn.ProviderGoogle);

    private async void TelegramSignIn_Click(object sender, RoutedEventArgs e) => await BrowserSignInAsync(ColituBrowserSignIn.ProviderTelegram);

    private void BrowserSignInCancel_Click(object sender, RoutedEventArgs e) => _browserSignInCts?.Cancel();

    private void SetBrowserSignInWaiting(bool waiting)
    {
        // "Continue in your browser…" + "Cancel" in place of the methods (and of the sign-up form).
        _browserWaiting = waiting;
        ApplyAuthMode();
    }

    private async Task BrowserSignInAsync(string provider)
    {
        if (_authBusy)
        {
            return;
        }
        SetAuthBusy(true);
        HideAuthError();
        using var cts = new CancellationTokenSource();
        _browserSignInCts = cts;
        SetBrowserSignInWaiting(true);
        try
        {
            var result = await _auth.BrowserSignInAsync(provider, cts.Token, _registerMode ? ColituReferral.NormalizeInvite(InviteBox.Text) : null);
            if (result.RequiresMfa)
            {
                ShowMfa(result);
                BringToFront();
                return;
            }
            if (!result.Success)
            {
                ShowAuthError(result.Error ?? Loc.I["err.generic"]);
                return;
            }
            if (result.RequiresEmailVerification)
            {
                ShowVerify(codeJustSent: true);
                BringToFront();
                return;
            }
            BringToFront();
            await EnterAppAsync(offline: false);
            if (result.DevicePaused != null)
            {
                await ShowPausedAsync(result.DevicePaused);
            }
        }
        catch (OperationCanceledException)
        {
            // "Vazgeç": back to the form, nothing to report.
        }
        catch (Exception ex)
        {
            ShowAuthError(ex is ColituApiException api ? api.Message : Loc.I["err.network"]);
        }
        finally
        {
            _browserSignInCts = null;
            SetBrowserSignInWaiting(false);
            SetAuthBusy(false);
        }
    }

    private void ShowAuthError(string message)
    {
        AuthErrorText.Text = message;
        AuthErrorBox.Visibility = Visibility.Visible;
        FadeIn(AuthErrorBox, 6);
    }

    private void HideAuthError() => AuthErrorBox.Visibility = Visibility.Collapsed;

    private void Forgot_Click(object sender, RoutedEventArgs e) => ShowReset(EmailBox.Text.Trim());

    private void TermsLink_Click(object sender, RoutedEventArgs e) => OpenUrl(LocalizedPath("/legal/terms"));

    private bool _signingOut;

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_signingOut)
        {
            return;
        }
        _signingOut = true;
        try
        {
            await _vpn.ForgetAccountAsync();
        }
        catch (Exception ex)
        {
            // Disconnecting failed: sign out all the same, a half signed-out app is worse.
            Logging.SaveLog("ColituMainWindow.SignOut", ex);
        }
        try
        {
            ClearAccountViews();
            await _auth.LogoutAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.SignOut", ex);
        }
        finally
        {
            _signingOut = false;
            ReturnToSignIn(AuthStep.Choose);
        }
    }
}
