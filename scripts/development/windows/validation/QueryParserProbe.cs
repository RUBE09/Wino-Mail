#:project ../../../../src/Wino.Mail.Search/Wino.Mail.Search.csproj
#:property TargetFramework=net11.0

using System;
using System.Collections.Generic;
using Wino.Mail.Search.Querying;

sealed class ProbeResolver : IPersonResolver
{
    public ResolvedPerson? Resolve(IReadOnlyList<string> words, bool includeAddressWords)
    {
        Console.WriteLine($"  Resolve([{string.Join("|", words)}], {includeAddressWords})");
        if (words.Count == 2 && words[0] == "john" && words[1] == "smith")
            return new ResolvedPerson("John Smith", [7]);
        if (words.Count == 1 && (words[0] == "alice" || words[0] == "zhang"))
            return new ResolvedPerson(words[0], [9]);
        return null;
    }
}

static class Program
{
    static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"FAIL: {name}");
        }

        Console.WriteLine($"PASS: {name}");
    }

    static void Show(string q)
    {
        var r = new ProbeResolver();
        var p = new QueryParser().Parse(q, r);
        Console.WriteLine($"Q: [{q}]");
        Console.WriteLine($"  TextTerms=[{string.Join("|", p.TextTerms)}] People=[{p.People.Count}] Parties=[{p.Parties.Count}] File=[{string.Join("|", p.FileNameTerms)}] Att={p.RequireAttachments} Empty={p.IsEmpty}");
        foreach (var c in p.Chips) Console.WriteLine($"  Chip {c.Kind} label=[{c.Label}] value=[{c.Value}] span=[{c.Start},{c.Length}] -> [{(c.Start >= 0 && c.Start + c.Length <= q.Length ? q.Substring(c.Start, c.Length) : "<bad>")}]");
        foreach (var party in p.Parties) Console.WriteLine($"  Party roles=[{string.Join("|", party.Roles)}] words=[{string.Join("|", party.Words)}] ids=[{string.Join("|", party.AddressIds)}]");
    }

    static void Main()
    {
        string[] qs = {
            "from:john",
            "from: john",
            "from:\"John Smith\"",
            "from: \"John Smith\"",
            "from:john@example.com",
            "to:alice cc:zhang bcc:mi",
            "has:attachment",
            "has: pdf",
            "\u6709\u9644\u4ef6",
            "\u6709\u9644\u4ef6\uff1aattachment",
            "\u53d1\u4ef6\u4eba\uff1a\u5f20\u4e09",
            "\u6536\u4ef6\u4eba\uff1a\u5f20\u4e09",
            "\u4e3b\u9898\uff1a\u4f60\u597d",
            "\u672a\u8bfb",
            "\"from:john\"",
            "\"John Smith\" rest",
            "\u201c\u53d1\u4ef6\u4eba\uff1a\u5f20\u4e09\u201d",
            "hello world",
            "\"hello world\"",
            "from:\"John Smith\" has:attachment report",
            "from:john, to:bob",
            "from:john\uff08comment\uff09",
            "\u9644\u4ef6\uff1apdf",
            "\u6587\u4ef6\u540d\uff1a\u62a5\u544a",
        };
        foreach (var q in qs) Show(q);

        var quoted = new QueryParser().Parse("\"John Smith\" rest", new ProbeResolver());
        Check(quoted.People.Count == 0 && quoted.Parties.Count == 0, "quoted text is not a person");
        Check(quoted.TextTerms.Contains("john") && quoted.TextTerms.Contains("smith") && quoted.TextTerms.Contains("rest"),
            "quoted text stays text");

        var unquoted = new QueryParser().Parse("John Smith rest", new ProbeResolver());
        Check(unquoted.People.Count == 1, "unquoted name resolves as a person");

        var combined = new QueryParser().Parse("\u53d1\u4ef6\u4eba\uff1aalice \u6709\u9644\u4ef6", null);
        Check(combined.Parties.Count == 1 && combined.RequireAttachments, "Chinese sender and attachment operators combine");

        var multipleParties = new QueryParser().Parse("\u6284\u9001\uff1acarol \u5bc6\u9001\uff1adan", null);
        Check(multipleParties.Parties.Count == 2, "multiple Chinese party operators parse independently");

        var quotedChinese = new QueryParser().Parse("\u201c\u53d1\u4ef6\u4eba\uff1aalice\u201d", null);
        Check(quotedChinese.Parties.Count == 0 && !quotedChinese.RequireAttachments, "quoted Chinese operators stay text");

        var prose = new QueryParser().Parse("\u8bf7\u67e5\u6536\u6709\u9644\u4ef6", null);
        Check(prose.Parties.Count == 0 && !prose.RequireAttachments, "prose does not trigger operators");

        var filename = new QueryParser().Parse("\u6587\u4ef6\u540d\uff1ainvoice.pdf", null);
        Check(filename.FileNameTerms.Count == 1 && filename.FileNameTerms[0] == "invoice.pdf",
            "Chinese filename operator keeps the filename term");
    }
}
