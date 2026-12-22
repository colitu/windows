namespace v2rayN.Services;

/// <summary>
/// Password-free sign-in with a code e-mailed to the address (POST /auth/email-code/start, then
/// /auth/email-code/verify). The verify answer is the same as /auth/login's: tokens, MFA challenge
/// or an error; an address without an account gets one (sign-up screening applies).
/// </summary>
public static class ColituEmailCode
{
    public const string StartPath = "/auth/email-code/start";
    public const string VerifyPath = "/auth/email-code/verify";

    /// <summary>The <c>POST /auth/email-code/start</c> body.</summary>
    public static Dictionary<string, object> StartBody(string email, string locale) => new()
    {
        ["email"] = email.Trim(),
        ["locale"] = locale
    };

    /// <summary>The <c>POST /auth/email-code/verify</c> body: "source" names the app; the invite is left out when empty.</summary>
    public static Dictionary<string, object> VerifyBody(string email, string code, string locale, string? invite)
    {
        var body = new Dictionary<string, object>
        {
            ["email"] = email.Trim(),
            ["code"] = code.Trim(),
            ["locale"] = locale,
            ["source"] = ColituReferral.SourceWindows
        };
        var normalized = ColituReferral.NormalizeInvite(invite);
        if (normalized != null)
        {
            body["invite"] = normalized;
        }
        return body;
    }
}
