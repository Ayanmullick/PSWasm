/* .NET regex diagnostic templates
 * The MIT License (MIT)
 *
 * Copyright (c) .NET Foundation and Contributors
 *
 * All rights reserved.
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */
using System.Text.RegularExpressions;

namespace PSWasm.Language;

internal static class PowerShellWasmRegexDiagnostics
{
    // English diagnostic templates adapted from .NET (MIT). Trimmed WASM uses resource keys with arguments.
    // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Text.RegularExpressions/src/Resources/Strings.resx
    // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Common/src/System/SR.cs#L66-L92
    internal static string ParseMessage(string pattern, RegexParseException error)
    {
        var prefix = $"MakeException, {pattern}, {error.Offset}, ";
        if (!error.Message.StartsWith(prefix, StringComparison.Ordinal)) return error.Message;
        var resource = error.Message[prefix.Length..];
        var separator = resource.IndexOf(", ", StringComparison.Ordinal);
        var argument = separator < 0 ? string.Empty : resource[(separator + 2)..];
        var reason = error.Error switch
        {
            RegexParseError.AlternationHasTooManyConditions => "Too many | in (?()|).",
            RegexParseError.AlternationHasMalformedCondition => "Illegal conditional (?(...)) expression.",
            RegexParseError.InvalidUnicodePropertyEscape => "Incomplete \\p{X} character escape.",
            RegexParseError.MalformedUnicodePropertyEscape => "Malformed \\p{X} character escape.",
            RegexParseError.UnrecognizedEscape => $"Unrecognized escape sequence \\{argument}.",
            RegexParseError.UnrecognizedControlCharacter => "Unrecognized control character.",
            RegexParseError.MissingControlCharacter => "Missing control character.",
            RegexParseError.InsufficientOrInvalidHexDigits => "Insufficient or invalid hexadecimal digits.",
            RegexParseError.QuantifierOrCaptureGroupOutOfRange => "Quantifier and capture group numbers must be less than or equal to Int32.MaxValue.",
            RegexParseError.UndefinedNamedReference => $"Reference to undefined group name '{argument}'.",
            RegexParseError.UndefinedNumberedReference => $"Reference to undefined group number {argument}.",
            RegexParseError.MalformedNamedReference => "Malformed \\k<...> named back reference.",
            RegexParseError.UnescapedEndingBackslash => "Illegal \\ at end of pattern.",
            RegexParseError.UnterminatedComment => "Unterminated (?#...) comment.",
            RegexParseError.InvalidGroupingConstruct => "Unrecognized grouping construct.",
            RegexParseError.AlternationHasNamedCapture => "Alternation conditions do not capture and cannot be named.",
            RegexParseError.AlternationHasComment => "Alternation conditions cannot be comments.",
            RegexParseError.AlternationHasMalformedReference => $"Conditional alternation is missing a closing parenthesis after the group number {argument}.",
            RegexParseError.AlternationHasUndefinedReference => $"Conditional alternation refers to an undefined group number {argument}.",
            RegexParseError.CaptureGroupNameInvalid => "Invalid group name: Group names must begin with a word character.",
            RegexParseError.CaptureGroupOfZero => "Capture number cannot be zero.",
            RegexParseError.UnterminatedBracket => "Unterminated [] set.",
            RegexParseError.ExclusionGroupNotLast => "A subtraction must be the last element in a character class.",
            RegexParseError.ReversedCharacterRange => "[x-y] range in reverse order.",
            RegexParseError.ShorthandClassInCharacterRange => $"Cannot include class \\{argument} in character range.",
            RegexParseError.InsufficientClosingParentheses => "Not enough )'s.",
            RegexParseError.ReversedQuantifierRange => "Illegal {x,y} with x > y.",
            RegexParseError.NestedQuantifiersNotParenthesized => $"Nested quantifier '{argument}'.",
            RegexParseError.QuantifierAfterNothing => $"Quantifier '{argument}' following nothing.",
            RegexParseError.InsufficientOpeningParentheses => "Too many )'s.",
            RegexParseError.UnrecognizedUnicodeProperty => $"Unknown property '{argument}'.",
            _ => resource
        };
        return $"Invalid pattern '{pattern}' at offset {error.Offset}. {reason}";
    }
}

