# Leaf Mail

Leaf Mail is a native Windows mail app for Gmail. It sorts your mail the same way as Spark, and it does not use a web browser.

> Leaf Mail is an independent app. Google does not endorse or sponsor it. Gmail is a trademark of Google LLC.

## Features

- **Smart Inbox.** New senders, pinned mail and priority mail show at the top. Mail from people, notifications and newsletters show below.
- **Done, Pin, Snooze and Sweep.** Move mail out of your inbox fast. You can undo each action.
- **Gatekeeper.** You decide if mail from a new sender can come into your inbox.
- **More than one Gmail account.** See the mail of all your accounts in one inbox, or one account at a time.
- **Gmail labels, drafts and signatures.** Leaf Mail uses the labels, drafts and signatures that you have in Gmail.
- **Undo Send.** Stop a mail for some seconds after you click **Send**.
- **Print and PDF.** Print a conversation, or save it as a PDF.
- **Search.** Find mail by sender, subject or text.
- **Keyboard shortcuts.** Use the Gmail shortcuts. Press Ctrl+K to open the command bar.
- **Dark mode for emails.** Read HTML mail with dark colors.
- **One-time codes.** Leaf Mail copies sign-in codes from new mail for you.
- **Photos and logos.** See the photos of your contacts and the logos of companies.
- **Notifications.** Get a notification for new mail. Click **Done** or **Mark as read** on the notification.
- **Tray and start with Windows.** Leaf Mail can stay in the tray and start when you sign in to Windows.

## Install

### Prerequisites

- Windows 11 x64
- The [Windows App SDK 2.5 runtime](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) and the WinUI 2.8 framework package (`Microsoft.UI.Xaml.2.8`)
- A Gmail account

> The release package has a self-signed certificate. You must trust the certificate one time before you install the package.

1. Go to the [latest release](https://github.com/artistro08/leaf-mail/releases/latest).
2. Download `LeafMail-x64.msix` and `LeafMail.cer`.
3. Open PowerShell as administrator in your Downloads folder.
4. Run this command to trust the certificate:

   ```powershell
   Import-Certificate -FilePath .\LeafMail.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```

5. Double-click `LeafMail-x64.msix`.
6. Click **Install**.
7. Open Leaf Mail from the Start menu.
8. Sign in with Google, or with your Gmail address and an app password.

> To use Google sign-in, you must make your own Google client first. See [Set Up Google Sign-In](#set-up-google-sign-in).

## Set Up Google Sign-In

With Google sign-in, you do not need an app password. Leaf Mail also gets your contacts and their photos. You make your own Google Cloud client one time.

1. Go to the [Google Cloud console](https://console.cloud.google.com/).
2. Make a new project. You can use any name, for example "Leaf Mail".
3. Go to **APIs & Services → Library**.
4. Enable the **Gmail API** and the **People API**.
5. Go to **APIs & Services → OAuth consent screen**.
6. Select **External** as the user type.
7. Type the app name and your email.
8. Add your Gmail address to **Test users**.
9. Add these scopes:

   ```text
   https://mail.google.com/
   https://www.googleapis.com/auth/contacts.readonly
   https://www.googleapis.com/auth/contacts.other.readonly
   https://www.googleapis.com/auth/userinfo.profile
   https://www.googleapis.com/auth/userinfo.email
   https://www.googleapis.com/auth/gmail.settings.basic
   openid
   ```

10. Set the publishing status to **In production**.
11. Go to **APIs & Services → Credentials**.
12. Click **Create credentials → OAuth client ID**.
13. Select **Desktop app** as the application type.
14. Copy the **Client ID** and the **Client secret**.
15. In Leaf Mail, open **Settings → Google sign-in**.
16. Paste the **Client ID** and the **Client secret**, then click **Save**.
17. Click **Sign in with Google**.
18. In your browser, select your Gmail account and allow access.

> Keep the publishing status at **In production**. If the status is **Testing**, Google stops your sign-in after 7 days.

> Google shows the message "Google hasn't verified this app". This is normal for a client that you make for yourself. Click **Advanced**, then go to your app.

## Make a Release

### Prerequisites

- Windows 11 x64
- [Visual Studio 2026](https://visualstudio.microsoft.com/) with these workloads: **.NET desktop development**, **Desktop development with C++** and **WinUI application development** (with **Universal Windows Platform tools**)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Rust](https://rustup.rs/) stable, with the `x86_64-pc-windows-msvc` target
- The Windows SDK (it has `makeappx.exe` and `signtool.exe`)
- A code signing certificate in your personal certificate store (`Cert:\CurrentUser\My`)
- The [GitHub CLI](https://cli.github.com/)

1. Open **Developer PowerShell for VS 2026** in the repository folder.
2. Run this command to build and sign the package. Use the thumbprint of your certificate:

   ```powershell
   .\scripts\Build-Msix.ps1 -Thumbprint <your-certificate-thumbprint>
   ```

3. Make sure that `artifacts\LeafMail-x64.msix` exists.
4. Run this command to export the public part of your certificate:

   ```powershell
   Export-Certificate -Cert Cert:\CurrentUser\My\<your-certificate-thumbprint> -FilePath artifacts\LeafMail.cer
   ```

5. Run this command to publish the release. Change `v1.0.0` to the new version:

   ```powershell
   gh release create v1.0.0 artifacts\LeafMail-x64.msix artifacts\LeafMail.cer --title "Leaf Mail v1.0.0"
   ```

> Do not upload a `.pfx` file. A `.pfx` file has your private key.

> The first build compiles the Rust core and litehtml. It takes a long time.

## Third-Party

Leaf Mail uses [litehtml](https://github.com/litehtml/litehtml) (BSD-3-Clause) and [gumbo](https://codeberg.org/gumbo-parser/gumbo-parser) (Apache-2.0). See [NOTICE](NOTICE).
