
using System;
using Wino.Core.Domain;
using Wino.Mail.WinUI.Views.Abstract;
using Wino.NotificationHost.Contracts;

namespace Wino.Mail.WinUI.Views;

public sealed partial class WelcomePageV2 : WelcomePageV2Abstract
{
    public bool IsAgentMail => ReleaseIdentity.Current.IsAgentMail;

    public bool ShowsWinoBranding => !IsAgentMail;

    public bool ShowsWinoOnlineImport => !IsAgentMail;

    public string WelcomeTitle => IsAgentMail
        ? Translator.WelcomeWindow_Title.Replace("Wino Mail", ReleaseIdentity.Current.MailDisplayName, StringComparison.Ordinal)
        : Translator.WelcomeWindow_Title;

    public WelcomePageV2()
    {
        InitializeComponent();
    }
}
