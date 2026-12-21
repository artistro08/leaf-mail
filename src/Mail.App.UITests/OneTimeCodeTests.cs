using Mail.App.Views;

namespace Mail.App.UITests;

/// <summary>
/// The one-time codes of new mail. The finder sources are linked into this project, so these tests run without the app
///.
/// </summary>
[TestClass]
public sealed class OneTimeCodeTests
{
    /// <summary>
    /// The cases of Messages: a message that says it carries a code gives the digits of the code. The code is the number
    /// nearest the word "code". Any other message gives no code. The mail finder gives the same result.
    /// </summary>
    /// <param name="text">The message text.</param>
    /// <param name="expected">The code, or null.</param>
    [TestMethod]
    [DataRow("Your verification code is 482913", "482913")]
    [DataRow("G-482913 is your Google verification code.", "482913")]
    [DataRow("Use 4829 as your one-time passcode", "4829")]
    [DataRow("Your Bank login code: 123-456. Don't share it.", "123456")]
    [DataRow("Your OTP is 12345678", "12345678")]
    [DataRow("Chase acct 98765432: your verification code is 482913", "482913")]
    [DataRow("Call 555-1234 if you didn't request this code 482913", "482913")]
    [DataRow("$1234 charge, code 482913", "482913")]
    [DataRow("See you at 5, call me at 555-1234", null)]
    [DataRow("Call 555 1234 to verify", null)]
    [DataRow("Code expires 11/03/2026", null)]
    [DataRow("Can you pin the address? 1234 Main St", null)]
    [DataRow("Your order 48291 has shipped", null)]
    [DataRow("Your code is ready", null)]
    [DataRow("Your code costs $1,234.56", null)]
    [DataRow("Code 123456789 is too long", null)]
    [DataRow("رمز ٤٨٢٩١٣ code", null)]
    public void Find(string text, string? expected)
    {
        Assert.AreEqual(expected, OneTimeCode.Find(text));
        Assert.AreEqual(expected, MailCode.Find(text));
    }

    /// <summary>
    /// The email cases: the subject and body of a mail give its code. Order numbers, promo codes, years and phone
    /// numbers give none.
    /// </summary>
    /// <param name="text">The code text of the mail.</param>
    /// <param name="expected">The code, or null.</param>
    [TestMethod]
    [DataRow("Your sign-in code is 482913", "482913")]
    [DataRow("Order #12345678 has shipped", null)]
    [DataRow("Use promo code SAVE20", null)]
    [DataRow("© 2026 Example Inc. … verification code: 7351", "7351")]
    [DataRow("Call 555-123-4567 to verify", null)]
    [DataRow("Call (555) 123-4567 to verify", null)]
    [DataRow("Your code: 123 456", "123456")]
    [DataRow("Your sign-in code\nYour verification code is 482913\nQuestions? Call 555.123.4567.", "482913")]
    // Years
    [DataRow("Verify your email\nThanks for joining.\n© 2026 Example Inc.", null)]
    [DataRow("Your code expires soon. Copyright 2019-2026 Example", null)]
    [DataRow("Verification\nSent December 18, 2026. Your code is 482913", "482913")]
    [DataRow("Your code is 2026", "2026")]
    // Dates and times
    [DataRow("Verify your account by 2026-12-18 at 10:30 AM", null)]
    [DataRow("Your code was sent on 18 Dec 2026, 14:05", null)]
    [DataRow("Code sent 12/18/2026 10:30: 482913", "482913")]
    // Order and invoice numbers
    [DataRow("Order #48291 confirmed. Verify your email address.", null)]
    [DataRow("Invoice 20261218: verification needed", null)]
    [DataRow("Invoice INV-48291 paid. Your verification code is 731905", "731905")]
    [DataRow("Verify your account\n482913", "482913")]
    [DataRow("Use this code to verify your account: 482913", "482913")]
    [DataRow("Account number 99887766. Your verification code is 731905", "731905")]
    // Prices
    [DataRow("Verify your payment of 1234 USD", null)]
    [DataRow("Verify your payment of EUR 1,234.50", null)]
    [DataRow("Your code costs $4829", null)]
    // Phone numbers
    [DataRow("To verify, call +44 20 7946 0958", null)]
    [DataRow("To verify, call +1 (800) 555-0199", null)]
    [DataRow("Code questions? Call 1-800-555-0199", null)]
    // Real codes
    [DataRow("Your code is 482913", "482913")]
    [DataRow("G-123456 is your Google verification code.", "123456")]
    [DataRow("Your code is 123 456", "123456")]
    [DataRow("Your login code: AB12CD", "AB12CD")]
    [DataRow("Your code is 9K4T7Q", "9K4T7Q")]
    [DataRow("Use promo code SAVE20 at checkout", null)]
    [DataRow("Use promo code: SAVE20 at checkout", null)]
    [DataRow("Tracking code: ZX9912", null)]
    // Issue #2: a number far from the keyword is no code, as in a security report.
    [DataRow("Security activity for your site\nTop IPs Blocked\nIP Country Block Count\n41.90.115.5 Kenya 6509\n106.222.202.79 India 293\nTop Countries Blocked\nKenya 2 6782\nIndia 13 674\nTop Failed Logins\nadmin 28 No\nroot 2 No\nRecently Blocked Attacks\nDecember 20, 4:10pm\nBlocked for WordPress Core - Unauthenticated Remote Code Execution", null)]
    [DataRow("Here's the sign-in link you requested\n<https://example.com/login?token=%2522signature%2522%253A4829>\nVerify it's you", null)]
    [DataRow("Your sign-in code\n\nEnter this code on the sign-in page to finish signing in to your account:\n\n482913", "482913")]
    public void FindInMail(string text, string? expected) => Assert.AreEqual(expected, MailCode.Find(text));

    /// <summary>
    /// The Copy code button of a notification copies only a code that <see cref="MailCode.Find"/> can give.
    /// </summary>
    /// <param name="code">The code in the button's arguments.</param>
    /// <param name="expected">True when it may go to the clipboard.</param>
    [TestMethod]
    [DataRow("482913", true)]
    [DataRow("AB12CD", true)]
    [DataRow("123", false)]
    [DataRow("123456789", false)]
    [DataRow("ab12cd", false)]
    [DataRow("48 29", false)]
    public void IsCode(string code, bool expected) => Assert.AreEqual(expected, MailCode.IsCode(code));

    /// <summary>
    /// A code is copied only from mail sent less than 15 minutes ago. A send time a little in the future counts as
    /// fresh.
    /// </summary>
    /// <param name="ageSeconds">How long ago the mail was sent.</param>
    /// <param name="expected">True when the code is copied.</param>
    [TestMethod]
    [DataRow(0, true)]
    [DataRow(14 * 60 + 59, true)]
    [DataRow(15 * 60, false)]
    [DataRow(60 * 60, false)]
    [DataRow(-120, true)]
    public void IsFresh(int ageSeconds, bool expected)
    {
        var now = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
        Assert.AreEqual(expected, MailCode.IsFresh(now.ToUnixTimeSeconds() - ageSeconds, now));
    }
}
