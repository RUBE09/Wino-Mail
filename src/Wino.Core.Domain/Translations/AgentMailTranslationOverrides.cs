using System.Collections.Generic;
using Wino.Core.Domain.Enums;

namespace Wino.Core.Domain.Translations;

// Fork-local copy. Managed translation resources stay untouched so upstream locale updates can be merged cleanly.
internal static class AgentMailTranslationOverrides
{
    private static readonly Dictionary<string, string> SimplifiedChinese = new()
    {
        ["ProviderSelection_Subtitle"] = "选择服务商添加邮箱。Gmail / Outlook 推荐 OAuth 浏览器登录，QQ / 163 需使用授权码，企业邮箱可手动配置 IMAP/SMTP。",
        ["AdvancedSearch_Chip_From"] = "发件人：{0}",
        ["AdvancedSearch_Chip_To"] = "收件人：{0}",
        ["ProviderDetail_IMAP_Description"] = "企业或自定义邮箱可手动填写 IMAP/SMTP 服务器、端口和加密方式；QQ / 163 邮箱请使用授权码连接。",
        ["BasicIMAPSetupDialog_Description"] = "QQ / 163 邮箱请先在网页版设置中开启 IMAP/SMTP 并生成授权码；企业邮箱请填写管理员提供的服务器、端口和账号。",
        ["ProviderSelection_AppPasswordHeader"] = "授权码 / 应用专用密码",
        ["ProviderSelection_AppPasswordHelp"] = "如何获取 QQ / 163 授权码或应用专用密码？",
        ["ProviderSelection_SetupHint_AuthorizationCodeRequired"] = "请先在 {0} 网页版设置中开启 IMAP/SMTP 并生成授权码；请填写该授权码，而非邮箱登录密码。",
        ["AccountSetup_Option_AppPassword"] = "授权码 / 应用专用密码",
        ["AccountSetup_Option_AppPasswordDescription"] = "QQ / 163 邮箱需在网页版设置中开启 IMAP/SMTP 并生成授权码；其他服务商通常在账户安全设置中创建应用专用密码。",
        ["AccountSetup_Option_AccountPasswordDescription"] = "你的邮箱登录密码；适用于使用密码登录的企业或自定义邮箱。QQ / 163 请改用授权码，Gmail / Outlook 请使用 OAuth 登录。",
        ["ImapCalDavSettingsPage_AdvancedSectionDescription"] = "自动发现不可用或不正确时，请手动输入服务器设置。企业邮箱请向管理员获取 IMAP/SMTP 地址、端口和加密方式。",
        ["AccountSetup_Evidence_GoogleDomain"] = "{0} 地址属于 Google 帐户。将使用 Gmail 的 OAuth 浏览器登录，而非手动 IMAP；请在 Google 页面完成授权，不要使用应用专用密码。浏览器和应用均需能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点；若 Google 被屏蔽，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱。",
        ["AccountSetup_Evidence_GoogleMx"] = "该域名的邮件由 Google 托管。将使用 Gmail 的 OAuth 浏览器登录；浏览器和应用均需能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点；若 Google 被屏蔽，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱。",
        ["AccountSetup_Why_GoogleMx"] = "Google 托管 {0} 的邮件；浏览器和应用均需能访问 Google 的授权、令牌、个人资料和 Gmail API 端点，受限网络请使用系统代理或 VPN，或改用 IMAP 邮箱。",
        ["AccountSetup_Why_GoogleImapHost"] = "在 {0} 发现 Google 邮件服务器；浏览器和应用均需能访问 Google 的授权、令牌、个人资料和 Gmail API 端点，受限网络请使用系统代理或 VPN，或改用 IMAP 邮箱。",
        ["AccountSetup_Evidence_MicrosoftDomain"] = "{0} 地址属于 Microsoft 帐户。将使用 Outlook 的 OAuth 浏览器登录，而非手动 IMAP；请在 Microsoft 页面完成授权，不要使用应用密码。",
        ["AccountSetup_Evidence_GoogleImapHost"] = "该邮件服务器属于 Google。将使用 Gmail 的 OAuth 浏览器登录，而非手动 IMAP；请完成 Google 授权。浏览器和应用均需能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点；若 Google 被屏蔽，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱。",
        ["AccountSetup_Evidence_MicrosoftImapHost"] = "该邮件服务器属于 Microsoft。将使用 Outlook 的 OAuth 浏览器登录，而非手动 IMAP；请完成 Microsoft 授权。",
        ["AccountSetup_Option_Browser"] = "通过浏览器登录（OAuth）",
        ["AccountSetup_Option_BrowserDescription"] = "推荐 Gmail / Outlook 使用。将跳转到 {0} 的官方 OAuth 页面授权，无需填写邮箱密码。Gmail / Google Workspace 的浏览器登录需浏览器和应用均能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点；若 Google 被屏蔽，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱。",
        ["AccountSetup_Option_BrowserDescriptionOrganization"] = "推荐企业 Google Workspace / Microsoft 365 邮箱使用。将跳转到组织的 OAuth 登录页面授权，无需填写邮箱密码。Google Workspace 的浏览器登录需浏览器和应用均能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点；若 Google 被屏蔽，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱。",
        ["ProviderSelection_CapabilityProviderDescription_OAuth"] = "Gmail 和 Outlook 推荐 OAuth 浏览器登录：下一步通过官方授权页面安全连接，无需填写邮箱密码；启用日历后将自动连接 Outlook 或 Google 日历。",
        ["ProviderSelection_CapabilityProviderDescription_SpecialImap"] = "下一步输入 IMAP/SMTP 凭据；QQ / 163 邮箱请填写授权码。日历可使用提供商的 CalDAV 设置，或仅保存在此设备。",
        ["ProviderSelection_CapabilityProviderDescription_CustomServer"] = "企业或自定义邮箱在下一步填写 IMAP/SMTP 服务器、端口和加密方式；日历可使用 CalDAV 或仅保存在此设备。",
        ["ImapSetup_AppPasswordGenericHint"] = "QQ / 163 邮箱请先在网页版设置中开启 IMAP/SMTP 并生成授权码，再填写该授权码；其他服务商启用了两步验证时，可能需要使用应用专用密码。",
        ["ImapSetup_AppPasswordProviderHint"] = "{0}：QQ / 163 邮箱请先在网页版设置中开启 IMAP/SMTP 并生成授权码，再填写该授权码而非邮箱登录密码；其他服务商请按其要求填写应用专用密码。",
        ["ImapSetup_AppPasswordHelpLink"] = "如何在网页版开启 IMAP/SMTP 并获取授权码 / 应用专用密码",
        ["AccountSetup_SetUpManually"] = "手动设置 IMAP/SMTP",
        ["AccountSetup_SignInOptionsHeader"] = "选择登录方式（Gmail / Outlook 推荐 OAuth；QQ / 163 使用授权码）",
        ["AccountSetup_NotFoundMessage"] = "找不到 {0} 的邮件服务器。企业邮箱请向管理员获取 IMAP/SMTP 服务器后手动填写，或检查地址。",
        ["AccountSetup_Shelf_Default"] = "继续后会查找托管您地址的服务。",
        ["SettingsOptions_HeroDescription"] = "定制您的 Agent Mail 体验",
        ["SettingsHome_QuickSettings_Description"] = "使用导航菜单完全自定义并访问 Agent Mail 的所有功能。",
        ["SettingsLanguage_Description"] = "更改 Agent Mail 的显示语言。",
        ["SettingsElementTheme_SelectThemeDescription"] = "为 Agent Mail 选择主题",
        ["SettingsAbout_Description"] = "了解关于 Agent Mail 的信息。"
    };

    public static void Apply(AppLanguage language, Dictionary<string, string> values)
    {
        if (language != AppLanguage.Chinese)
            return;

        foreach (var pair in SimplifiedChinese)
        {
            if (values.ContainsKey(pair.Key))
                values[pair.Key] = pair.Value;
        }
    }
}
