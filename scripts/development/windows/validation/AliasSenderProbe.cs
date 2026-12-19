#:project ../../../../src/Wino.Core.Domain/Wino.Core.Domain.csproj
#:property TargetFramework=net11.0

using System;
using Wino.Core.Domain.Entities.Mail;

static class Program
{
    static void Check(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException($"FAIL: {name}");
        Console.WriteLine($"PASS: {name}");
    }

    static void Main()
    {
        var root = new MailAccountAlias { AliasAddress = "main@example.com", IsRootAlias = true };
        Check(root.ResolveSenderName("Main Name") == "Main Name", "root alias keeps account sender name");

        var alias = new MailAccountAlias { AliasAddress = "alias@example.com", IsRootAlias = false };
        Check(alias.ResolveSenderName("Main Name") == "alias@example.com", "alias without sender name does not expose main name");

        var namedAlias = new MailAccountAlias { AliasAddress = "alias@example.com", AliasSenderName = "Alias Display Name" };
        Check(namedAlias.ResolveSenderName("Main Name") == "Alias Display Name", "explicit alias sender name stays preferred");

        var namedRoot = new MailAccountAlias { AliasAddress = "main@example.com", IsRootAlias = true, AliasSenderName = "Root Display Name" };
        Check(namedRoot.ResolveSenderName("Main Name") == "Root Display Name", "explicit root sender name stays preferred");
    }
}
