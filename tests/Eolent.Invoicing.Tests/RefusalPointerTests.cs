using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Eolent.Architecture;

namespace Eolent.Invoicing.Tests;

/// <summary>
/// The pointer of a refusal is a JSON Pointer (spec/error-format.md section 4) and the kernel sends it as it is given, so every
/// refusal the sources of the module make is read here. A pointer is a text that begins with "/", or a variable whose name ends
/// in "Pointer" and is set from such a text. The pointers of the validators are made by the kernel.
/// </summary>
public sealed partial class RefusalPointerTests
{
    [Fact]
    public void Every_pointer_of_a_refusal_begins_with_a_slash()
    {
        var wrong = new List<string>();
        var seen = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(ProjectGraph.FindRoot("Eolent.Invoicing.sln"), "src"), "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            foreach (Match match in Refusal().Matches(source))
            {
                var arguments = Arguments(source, match.Index + match.Length);
                var position = match.Value.StartsWith("new", StringComparison.Ordinal) ? 1 : 0;
                if (arguments.Count > position)
                {
                    seen++;
                    if (!IsPointer(arguments[position]))
                    {
                        wrong.Add($"{name}: {arguments[position]}");
                    }
                }
            }

            wrong.AddRange(PointerVariable().Matches(source).Where(m => !IsPointer(m.Groups["value"].Value)).Select(m => $"{name}: {m.Value}"));

            // The ways to make an item that the reading above does not see.
            wrong.AddRange(Unread().Matches(source).Select(m => $"{name}: {m.Value}"));
        }

        Assert.Empty(wrong);
        Assert.True(seen > 100, $"Only {seen} pointers were read.");
    }

    private static bool IsPointer(string expression)
    {
        if (expression == "null" || Pointer().IsMatch(expression))
        {
            return true;
        }

        var choice = Choice().Match(expression);
        return choice.Success && IsPointer(choice.Groups["then"].Value) && IsPointer(choice.Groups["else"].Value);
    }

    // The arguments of a call, from just behind its opening parenthesis; commas in texts and brackets do not separate.
    private static List<string> Arguments(string source, int start)
    {
        var arguments = new List<string>();
        var depth = 0;
        var text = false;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (text)
            {
                i += c == '\\' ? 1 : 0;
                text = c != '"';
            }
            else if (c == '"')
            {
                text = true;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (depth > 0 && c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (depth == 0 && c is ',' or ')')
            {
                arguments.Add(source[start..i].Trim());
                start = i + 1;
                if (c == ')')
                {
                    break;
                }
            }
        }

        return arguments;
    }

    [GeneratedRegex(@"new ValidationItem\(|ValidationItem\.(?:Invalid|Required)\(")]
    private static partial Regex Refusal();

    // A name that ends in "Pointer" passes by its name on purpose: its value is checked where the same file assigns it, and a caller in another file is read as a refusal of its own.
    [GeneratedRegex(@"^(?:""/|\$""/|FormattableString\.Invariant\(\$""/|\w*Pointer\b)")]
    private static partial Regex Pointer();

    [GeneratedRegex(@"\b\w*Pointer = (?<value>[^;]+);")]
    private static partial Regex PointerVariable();

    [GeneratedRegex(@"^.+? \? (?<then>""[^""]*"") : (?<else>""[^""]*"")$")]
    private static partial Regex Choice();

    [GeneratedRegex(@"\bBodyPath\s*=[^=]|\bValidationItem\??\s+\w+\s*=\s*new\s*\(|ValidationItem\.(?:Invalid|Required)\b(?!\()")]
    private static partial Regex Unread();
}
