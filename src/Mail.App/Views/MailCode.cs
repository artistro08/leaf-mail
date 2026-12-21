using System.Text.RegularExpressions;

namespace Mail.App.Views;

/// <summary>
/// Finds the one-time code in the <c>code_text</c> of new mail, with the rules of <see cref="OneTimeCode"/>.
/// </summary>
/// <remarks>
/// Mail is longer than a text message, so it holds more numbers that are no code. Before the rules of Messages run,
/// this class removes them: links ("https://example.com/?id=4829"), full phone numbers ("555-123-4567",
/// "+44 20 7946 0958"), years ("© 2026", "Dec 18, 2026", "2026-12-18"), order, invoice and account numbers
/// ("Order #48291"), and prices in words ("1234 USD"). A year right after "code is" stays, as a code. The rules of
/// Messages stay as they are, with the code at most 100 characters from its keyword. One addition: a mixed code of
/// capitals and digits right after "code:" or "code is" ("code: AB12CD") counts too, but not a promo code.
/// </remarks>
internal static partial class MailCode
{
    /// <summary>
    /// Gives the one-time code of a new mail.
    /// </summary>
    /// <param name="codeText">The subject and the new text of the mail.</param>
    /// <returns>The code: its digits, or its capitals and digits for a mixed code. Null when the mail has none.</returns>
    public static string? Find(string codeText)
    {
        string text = Link().Replace(codeText, " ");
        text        = PhoneNumber().Replace(text, " ");
        text        = InternationalNumber().Replace(text, " ");
        text        = Reference().Replace(text, " ");
        text        = Price().Replace(text, " ");
        text        = Year().Replace(text, " ");
        // "code: X" alone is also how a shop or a parcel names a code, so a mixed one after a colon needs a sign-in word.
        Match mixed = Mixed().Match(text);
        return mixed.Success && (mixed.Groups["is"].Success || SignIn().IsMatch(text)) ? mixed.Groups["code"].Value : OneTimeCode.Find(text, MaxCodeDistance);
    }

    // The most characters between "code" (or another keyword) and the code itself. A sign-in mail puts them together
    // (27 at most in real mail), while a report that says "Remote Code Execution" far below a table of counts must not
    // give one of the counts (145 and more in real mail), even when it is the only number.
    // ponytail: a code more than 100 characters under its only keyword (say, the keyword only in the subject) is
    // missed. Measure from the body's own keyword, or in lines, if real mail shows it.
    private const int MaxCodeDistance = 100;

    /// <summary>
    /// Tells whether a code can be one that <see cref="Find"/> gives: 4 to 8 ASCII digits or capitals.
    /// </summary>
    /// <param name="code">The code.</param>
    /// <returns>True for a code that may go to the clipboard.</returns>
    public static bool IsCode(string code) => code.Length is >= 4 and <= 8 && code.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    /// <summary>
    /// Gets the longest age of a mail whose code is copied. An older code has likely run out.
    /// </summary>
    public static TimeSpan FreshFor { get; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Gives true when a mail is new enough for its code to be copied: sent less than <see cref="FreshFor"/> ago. A
    /// send time a little in the future (a fast clock of the sender) counts as fresh.
    /// </summary>
    /// <param name="date">The send time of the mail, in Unix seconds.</param>
    /// <param name="now">The time now.</param>
    /// <returns>True when the code can be copied.</returns>
    public static bool IsFresh(long date, DateTimeOffset now) => now.ToUnixTimeSeconds() - date < (long)FreshFor.TotalSeconds;

    // A web link, up to the next space or bracket. Its numbers are ids and encoded text, not a code.
    [GeneratedRegex(@"\bhttps?://[^\s<>\[\]()""]+", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    // 3 digits, 3 digits and 4 digits, with a dash, a space or a dot between them. The area code can have parentheses.
    // ponytail: only North American numbers. Other formats (+44 20 7946 0958) can still give a part as a code. Add their
    // patterns if real mail shows it.
    [GeneratedRegex(@"(?<!\d)\(?[0-9]{3}\)?[- .][0-9]{3}[- .][0-9]{4}(?!\d)")]
    private static partial Regex PhoneNumber();

    // A number that starts with "+" and a country code, with spaces, dots, dashes or parentheses in it.
    [GeneratedRegex(@"\+[0-9][0-9 ().-]{6,}[0-9]")]
    private static partial Regex InternationalNumber();

    // An order, invoice or other reference number, with its label, or any number after "#". The number must hold a
    // digit, so "account verification code" stays, and stays on the line of its label. Account, ticket, case and
    // booking are also words of a sign-in mail ("verify your account: 482913"), so they need "number", "no." or "#".
    [GeneratedRegex(@"\b(?:order|invoice|receipt|ref(?:erence)?|tracking|transaction|reservation)[ \t]*(?:number|no\.?|num)?[ \t]*[:#]?[ \t]*(?=[a-z-]*[0-9])[a-z0-9-]+|\b(?:account|acct|ticket|case|booking)[ \t]*(?:number|no\.?|num|#)[ \t]*[:#]?[ \t]*(?=[a-z-]*[0-9])[a-z0-9-]+|#[ \t]*[0-9]+", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    // An amount with its currency in letters. Messages already skips "$", "€" and "£".
    [GeneratedRegex(@"\b(?:usd|eur|gbp|cad|aud)\s*[0-9][0-9,.]*|\b[0-9][0-9,.]*\s*(?:usd|eur|gbp|cad|aud|dollars|euros)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Price();

    // A year from 1900 to 2099 alone: in a date, a copyright line or a sentence. Right after "code is" or "code:" it
    // stays, as a code.
    // ponytail: a real 4-digit code from 1900 to 2099 that stands away from the word "code" is lost. Rare: 2% of
    // 4-digit codes, and most codes have 6 digits.
    [GeneratedRegex(@"(?<!\b(?:code|passcode|otp)\s*(?:is\s*)?:?\s*)(?<![0-9A-Za-z])(?:19|20)[0-9]{2}(?![0-9A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Year();

    // A mixed code of 4 to 8 capitals and digits, with at least one of each, right after "code is" or "code:". A
    // promo, coupon or other shop code is no sign-in code.
    [GeneratedRegex(@"(?<!(?i:promo|promotional|coupon|discount|gift|referral|voucher|offer)\s+)\b(?i:code|passcode|otp)\b\s*(?:(?<is>(?i:is))\s*:?|:)\s*(?<code>(?=[A-Z]*[0-9])(?=[0-9]*[A-Z])[A-Z0-9]{4,8})(?![A-Za-z0-9])")]
    private static partial Regex Mixed();

    // A word of a sign-in mail, for a mixed code after "code:".
    [GeneratedRegex(@"\b(?:verification|verify|sign[- ]?in|log[- ]?in|security|one[- ]time|2fa|passcode|otp|authenticat\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SignIn();
}
