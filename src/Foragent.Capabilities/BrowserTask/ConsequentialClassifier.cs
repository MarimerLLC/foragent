using System.Text.RegularExpressions;
using Foragent.Browser;

namespace Foragent.Capabilities.BrowserTask;

/// <summary>
/// Classifies a click target from its <see cref="ElementDescription"/>. This
/// is a backstop behind the planner rule ("call confirm before anything that
/// posts, sends, submits, deletes or publishes"), not a guarantee: a false
/// positive costs one extra confirmation, a false negative falls back to the
/// planner rule.
/// </summary>
internal static partial class ConsequentialClassifier
{
    /// <summary>
    /// True when clicking the element likely changes something outside the
    /// browser: its accessible name names a consequential verb, or it is the
    /// submit control of a <c>method=post</c> form.
    /// </summary>
    public static bool IsConsequential(ElementDescription element) =>
        ConsequentialName().IsMatch(element.Name)
        || (IsSubmitControl(element) && element.FormMethod == "post");

    /// <summary>
    /// True when the element names an action Foragent never takes, approved or
    /// not (spec §7.3): account creation and financial transactions.
    /// </summary>
    public static bool IsProhibited(ElementDescription element) => ProhibitedName().IsMatch(element.Name);

    /// <summary>
    /// True for fields whose typed value must never be shown back: passwords
    /// and one-time codes.
    /// </summary>
    public static bool IsSecretField(ElementDescription? element) =>
        element is null
        || element.InputType == "password"
        || string.Equals(element.Autocomplete, "one-time-code", StringComparison.OrdinalIgnoreCase)
        || string.Equals(element.Autocomplete, "current-password", StringComparison.OrdinalIgnoreCase)
        || string.Equals(element.Autocomplete, "new-password", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a control that only signs in: named "Log in" / "Sign in" and
    /// nothing consequential or prohibited. <c>browser_task</c> lets it
    /// through without a confirmation only right after <c>fill_credential</c>
    /// on the same page.
    /// </summary>
    public static bool IsLoginSubmit(ElementDescription element) =>
        LoginName().IsMatch(element.Name)
        && !ConsequentialName().IsMatch(element.Name)
        && !IsProhibited(element);

    /// <summary>
    /// Credential fields that name the account rather than prove it, so they
    /// may go into a plain text or email input. Every other field (password,
    /// pin, token…) goes only into a password input.
    /// </summary>
    public static bool IsIdentifierField(string field) => IdentifierFields.Contains(field);

    private static readonly HashSet<string> IdentifierFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "identifier", "username", "user", "email", "login", "handle", "account",
    };

    private static bool IsSubmitControl(ElementDescription element) =>
        element.InputType is "submit" or "image"
        && element.Tag is "button" or "input";

    [GeneratedRegex(
        @"\b(submit|send|post|publish|delete|remove|reply|comment|share|confirm|tweet|repost|retweet|unsubscribe)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConsequentialName();

    [GeneratedRegex(
        @"\b(create (an )?account|sign ?up|buy|purchase|pay|checkout|check out|place (your )?order|transfer)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProhibitedName();

    [GeneratedRegex(@"^\s*(log ?in|sign ?in)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginName();
}
