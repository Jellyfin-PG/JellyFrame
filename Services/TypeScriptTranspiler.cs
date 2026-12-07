using System;
using System.Collections.Generic;
using System.Text;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    /// <summary>
    /// Lightweight, zero-dependency TypeScript-to-JavaScript transpiler for
    /// JellyFrame client (<c>ts</c>) and server (<c>serverts</c>) mods.
    /// Strips TypeScript type annotations, interfaces, type aliases,
    /// generics, <c>as</c>/<c>satisfies</c> assertions, and emits standard
    /// JS IIFEs for <c>enum</c> declarations while preserving strings,
    /// template literals, regexes, and comments.
    /// </summary>
    public static class TypeScriptTranspiler
    {
        private enum TokKind
        {
            Word,
            Number,
            String,
            Template,
            Regex,
            Comment,
            Whitespace,
            Newline,
            Symbol
        }

        private readonly struct Tok
        {
            public readonly TokKind Kind;
            public readonly string Text;
            public Tok(TokKind kind, string text) { Kind = kind; Text = text; }
            public bool IsTrivia => Kind == TokKind.Whitespace || Kind == TokKind.Newline || Kind == TokKind.Comment;
        }

        public static string Transpile(string source)
        {
            if (string.IsNullOrEmpty(source)) return source ?? string.Empty;

            var tokens = Tokenize(source);
            var sb = new StringBuilder(source.Length);
            int i = 0;
            int n = tokens.Count;

            while (i < n)
            {
                var t = tokens[i];

                // 1. Statement-level TS declarations: interface, type, declare, import type, export type
                if (t.Kind == TokKind.Word && IsStatementStart(tokens, i))
                {
                    if (t.Text == "interface")
                    {
                        i = SkipInterfaceOrDeclareBlock(tokens, i);
                        continue;
                    }
                    if (t.Text == "type" && LooksLikeTypeAlias(tokens, i))
                    {
                        i = SkipTypeAlias(tokens, i);
                        continue;
                    }
                    if (t.Text == "declare")
                    {
                        i = SkipDeclare(tokens, i);
                        continue;
                    }
                    if (t.Text == "import" && NextSignificant(tokens, i + 1)?.Text == "type")
                    {
                        i = SkipUntilStatementEnd(tokens, i);
                        continue;
                    }
                    if (t.Text == "export")
                    {
                        var next = NextSignificant(tokens, i + 1);
                        if (next?.Text == "type")
                        {
                            i = SkipUntilStatementEnd(tokens, i);
                            continue;
                        }
                        if (next?.Text == "interface")
                        {
                            i = SkipInterfaceOrDeclareBlock(tokens, NextSignificantIndex(tokens, i + 1));
                            continue;
                        }
                        // Strip bare 'export' keyword for Jint / browser IIFE compatibility
                        i++;
                        if (i < n && tokens[i].Kind == TokKind.Whitespace) i++;
                        continue;
                    }
                    if (t.Text == "enum" || (t.Text == "const" && NextSignificant(tokens, i + 1)?.Text == "enum"))
                    {
                        i = EmitEnum(tokens, i, sb);
                        continue;
                    }
                }

                // 2. Class member modifiers: public / private / protected / readonly / override / abstract
                if (t.Kind == TokKind.Word &&
                    (t.Text == "public" || t.Text == "private" || t.Text == "protected" ||
                     t.Text == "readonly" || t.Text == "override" || t.Text == "abstract") &&
                    LooksLikeClassModifier(tokens, i))
                {
                    i++;
                    if (i < n && tokens[i].Kind == TokKind.Whitespace) i++;
                    continue;
                }

                // 3. 'as Type' and 'satisfies Type'
                if (t.Kind == TokKind.Word && (t.Text == "as" || t.Text == "satisfies") && LooksLikePostfixTypeOp(tokens, i))
                {
                    i = SkipTypeExpression(tokens, i + 1);
                    continue;
                }

                // 4. Generic type parameter/argument lists: fn<T>(...) or new Map<K, V>() or function foo<T>(...)
                if (t.Kind == TokKind.Symbol && t.Text == "<" && LooksLikeGenericList(tokens, i))
                {
                    int endGeneric = FindMatchingAngle(tokens, i);
                    if (endGeneric > i)
                    {
                        i = endGeneric + 1;
                        continue;
                    }
                }

                // 5. Type annotations ': Type' (when not ternary '? ... :' and not object literal '{ key: val }')
                if (t.Kind == TokKind.Symbol && t.Text == ":" && LooksLikeTypeAnnotation(tokens, i))
                {
                    i = SkipTypeAnnotation(tokens, i + 1);
                    continue;
                }

                // 6. Optional parameter marker 'param?: Type'
                if (t.Kind == TokKind.Symbol && t.Text == "?" && NextSignificant(tokens, i + 1)?.Text == ":")
                {
                    i++;
                    continue;
                }

                // 7. Non-null assertion 'expr!'
                if (t.Kind == TokKind.Symbol && t.Text == "!" && LooksLikeNonNullAssertion(tokens, i))
                {
                    i++;
                    continue;
                }

                sb.Append(t.Text);
                i++;
            }

            return sb.ToString();
        }

        private static bool IsStatementStart(List<Tok> tokens, int idx)
        {
            for (int j = idx - 1; j >= 0; j--)
            {
                if (tokens[j].Kind == TokKind.Whitespace || tokens[j].Kind == TokKind.Comment) continue;
                return tokens[j].Kind == TokKind.Newline ||
                       tokens[j].Text == ";" ||
                       tokens[j].Text == "{" ||
                       tokens[j].Text == "}";
            }
            return true;
        }

        private static bool LooksLikeTypeAlias(List<Tok> tokens, int idx)
        {
            int n1 = NextSignificantIndex(tokens, idx + 1);
            if (n1 < 0 || tokens[n1].Kind != TokKind.Word) return false;
            int n2 = NextSignificantIndex(tokens, n1 + 1);
            if (n2 < 0) return false;
            return tokens[n2].Text == "=" || tokens[n2].Text == "<";
        }

        private static bool LooksLikeClassModifier(List<Tok> tokens, int idx)
        {
            int next = NextSignificantIndex(tokens, idx + 1);
            if (next < 0) return false;
            return tokens[next].Kind == TokKind.Word;
        }

        private static bool LooksLikePostfixTypeOp(List<Tok> tokens, int idx)
        {
            int prev = PrevSignificantIndex(tokens, idx - 1);
            if (prev < 0) return false;
            var pt = tokens[prev];
            if (pt.Kind == TokKind.Word || pt.Kind == TokKind.Number || pt.Kind == TokKind.String ||
                pt.Kind == TokKind.Template || pt.Text == ")" || pt.Text == "]" || pt.Text == "}")
            {
                int next = NextSignificantIndex(tokens, idx + 1);
                if (next < 0) return false;
                var nt = tokens[next];
                return nt.Kind == TokKind.Word || nt.Text == "{" || nt.Text == "(" || nt.Text == "[";
            }
            return false;
        }

        private static bool LooksLikeGenericList(List<Tok> tokens, int idx)
        {
            int prev = PrevSignificantIndex(tokens, idx - 1);
            if (prev < 0) return false;
            var pt = tokens[prev];
            if (pt.Kind != TokKind.Word && pt.Text != ")" && pt.Text != "]") return false;
            if (pt.Text == "return" || pt.Text == "if" || pt.Text == "while" || pt.Text == "for") return false;

            int end = FindMatchingAngle(tokens, idx);
            if (end <= idx) return false;

            int after = NextSignificantIndex(tokens, end + 1);
            if (after < 0) return false;
            var at = tokens[after].Text;
            return at == "(" || at == "{" || at == "extends" || at == "implements" || at == "=";
        }

        private static int FindMatchingAngle(List<Tok> tokens, int openIdx)
        {
            int depth = 0;
            int paren = 0;
            int brace = 0;
            for (int j = openIdx; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.IsTrivia) continue;
                if (t.Text == "(") paren++;
                else if (t.Text == ")") { if (paren == 0) return -1; paren--; }
                else if (t.Text == "{") brace++;
                else if (t.Text == "}") { if (brace == 0) return -1; brace--; }
                else if (t.Text == "<" && paren == 0 && brace == 0) depth++;
                else if (t.Text == ">" && paren == 0 && brace == 0)
                {
                    depth--;
                    if (depth == 0) return j;
                }
                else if (t.Text == ";" || t.Text == "=>" && depth > 0 && paren == 0)
                {
                    // '=>' inside generic fn type is okay, ';' is not
                    if (t.Text == ";") return -1;
                }
            }
            return -1;
        }

        private static bool LooksLikeTypeAnnotation(List<Tok> tokens, int colonIdx)
        {
            int prev = PrevSignificantIndex(tokens, colonIdx - 1);
            if (prev < 0) return false;
            var pt = tokens[prev];

            // Function return type: `): ReturnType`
            if (pt.Text == ")")
            {
                // Make sure this isn't a ternary `cond ? (a) : (b)`
                return !IsInsideTernary(tokens, colonIdx);
            }

            // Parameter or variable annotation: `x: Type` or `x?: Type`
            if (pt.Text == "?")
                return true;

            if (pt.Kind != TokKind.Word)
                return false;

            // Check if we are inside `{ ... }` object literal vs parameter list / var decl
            // Look backwards for `var`/`let`/`const` or `(` without an unclosed `{`
            int parenDepth = 0;
            int braceDepth = 0;
            for (int j = prev - 1; j >= 0; j--)
            {
                var t = tokens[j];
                if (t.IsTrivia) continue;
                if (t.Text == ")") parenDepth++;
                else if (t.Text == "(")
                {
                    if (parenDepth == 0) return true; // inside parameter list!
                    parenDepth--;
                }
                else if (t.Text == "}") braceDepth++;
                else if (t.Text == "{")
                {
                    if (braceDepth == 0) return false; // inside object literal / block!
                    braceDepth--;
                }
                else if (t.Text == "?" && parenDepth == 0 && braceDepth == 0)
                {
                    return false; // ternary
                }
                else if ((t.Text == "var" || t.Text == "let" || t.Text == "const") && parenDepth == 0 && braceDepth == 0)
                {
                    return true;
                }
                else if (t.Text == ";" && parenDepth == 0 && braceDepth == 0)
                {
                    return false;
                }
            }
            return false;
        }

        private static bool IsInsideTernary(List<Tok> tokens, int colonIdx)
        {
            int paren = 0;
            for (int j = colonIdx - 1; j >= 0; j--)
            {
                var t = tokens[j];
                if (t.IsTrivia) continue;
                if (t.Text == ")") paren++;
                else if (t.Text == "(") paren--;
                else if (t.Text == "?" && paren == 0) return true;
                else if (t.Text == ";" || t.Text == "{" || t.Text == "=>") return false;
            }
            return false;
        }

        private static bool LooksLikeNonNullAssertion(List<Tok> tokens, int idx)
        {
            int prev = PrevSignificantIndex(tokens, idx - 1);
            if (prev < 0) return false;
            var pt = tokens[prev];
            if (pt.Kind != TokKind.Word && pt.Text != ")" && pt.Text != "]") return false;
            int next = idx + 1;
            if (next < tokens.Count && tokens[next].Text == "=") return false;
            return true;
        }

        private static int SkipInterfaceOrDeclareBlock(List<Tok> tokens, int start)
        {
            int brace = 0;
            bool seenOpen = false;
            for (int j = start; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.Text == "{") { brace++; seenOpen = true; }
                else if (t.Text == "}")
                {
                    brace--;
                    if (seenOpen && brace <= 0) return j + 1;
                }
            }
            return tokens.Count;
        }

        private static int SkipTypeAlias(List<Tok> tokens, int start)
            => SkipUntilStatementEnd(tokens, start);

        private static int SkipDeclare(List<Tok> tokens, int start)
        {
            for (int j = start + 1; j < tokens.Count; j++)
            {
                if (tokens[j].Text == "{") return SkipInterfaceOrDeclareBlock(tokens, j);
                if (tokens[j].Text == ";" || tokens[j].Kind == TokKind.Newline) return j + 1;
            }
            return tokens.Count;
        }

        private static int SkipUntilStatementEnd(List<Tok> tokens, int start)
        {
            int angle = 0, paren = 0, brace = 0, bracket = 0;
            for (int j = start; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.IsTrivia)
                {
                    if (t.Kind == TokKind.Newline && angle == 0 && paren == 0 && brace == 0 && bracket == 0)
                    {
                        var next = NextSignificant(tokens, j + 1);
                        if (next == null || (next.Value.Text != "|" && next.Value.Text != "&"))
                            return j + 1;
                    }
                    continue;
                }
                if (t.Text == "<") angle++;
                else if (t.Text == ">" && angle > 0) angle--;
                else if (t.Text == "(") paren++;
                else if (t.Text == ")" && paren > 0) paren--;
                else if (t.Text == "{") brace++;
                else if (t.Text == "}" && brace > 0) brace--;
                else if (t.Text == "[") bracket++;
                else if (t.Text == "]" && bracket > 0) bracket--;
                else if (t.Text == ";" && angle == 0 && paren == 0 && brace == 0 && bracket == 0)
                    return j + 1;
            }
            return tokens.Count;
        }

        private static int SkipTypeAnnotation(List<Tok> tokens, int start)
        {
            int angle = 0, paren = 0, brace = 0, bracket = 0;
            for (int j = start; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.IsTrivia) continue;

                if (angle == 0 && paren == 0 && brace == 0 && bracket == 0)
                {
                    if (t.Text == "=" || t.Text == "," || t.Text == ")" || t.Text == ";" || t.Text == "{")
                    {
                        // Handle `function foo(): { a: number } {` vs `function foo(): Foo {`
                        if (t.Text == "{")
                        {
                            int prev = PrevSignificantIndex(tokens, j - 1);
                            if (prev >= start && (tokens[prev].Text == "=>" || tokens[prev].Text == "|" || tokens[prev].Text == "&"))
                            {
                                brace++;
                                continue;
                            }
                        }
                        return j;
                    }
                    if (t.Text == "=>")
                    {
                        // Arrow function return type ends right before `=>`
                        return j;
                    }
                }

                if (t.Text == "<") angle++;
                else if (t.Text == ">" && angle > 0) angle--;
                else if (t.Text == "(") paren++;
                else if (t.Text == ")" && paren > 0) paren--;
                else if (t.Text == "{") brace++;
                else if (t.Text == "}" && brace > 0) brace--;
                else if (t.Text == "[") bracket++;
                else if (t.Text == "]" && bracket > 0) bracket--;
            }
            return tokens.Count;
        }

        private static int SkipTypeExpression(List<Tok> tokens, int start)
        {
            int angle = 0, paren = 0, brace = 0, bracket = 0;
            for (int j = start; j < tokens.Count; j++)
            {
                var t = tokens[j];
                if (t.Kind == TokKind.Newline && angle == 0 && paren == 0 && brace == 0 && bracket == 0)
                    return j;
                if (t.IsTrivia) continue;

                if (angle == 0 && paren == 0 && brace == 0 && bracket == 0)
                {
                    if (t.Text == ";" || t.Text == "," || t.Text == ")" || t.Text == "]" ||
                        t.Text == "}" || t.Text == "." || t.Text == "&&" || t.Text == "||" ||
                        t.Text == "===" || t.Text == "!==" || t.Text == "==" || t.Text == "!=" ||
                        t.Text == "+" || t.Text == "-" || t.Text == "?" || t.Text == ":")
                        return j;
                }

                if (t.Text == "<") angle++;
                else if (t.Text == ">" && angle > 0) angle--;
                else if (t.Text == "(") paren++;
                else if (t.Text == ")" && paren > 0) paren--;
                else if (t.Text == "{") brace++;
                else if (t.Text == "}" && brace > 0) brace--;
                else if (t.Text == "[") bracket++;
                else if (t.Text == "]" && bracket > 0) bracket--;
            }
            return tokens.Count;
        }

        private static int EmitEnum(List<Tok> tokens, int start, StringBuilder sb)
        {
            int idx = start;
            if (tokens[idx].Text == "const")
                idx = NextSignificantIndex(tokens, idx + 1);
            int nameIdx = NextSignificantIndex(tokens, idx + 1);
            if (nameIdx < 0) return start + 1;
            string enumName = tokens[nameIdx].Text;

            int openBrace = NextSignificantIndex(tokens, nameIdx + 1);
            if (openBrace < 0 || tokens[openBrace].Text != "{") return start + 1;

            int closeBrace = openBrace + 1;
            int depth = 1;
            var entries = new List<(string Key, string ValueExpr)>();
            var curKey = (string)null;
            var valSb = new StringBuilder();
            bool readingVal = false;
            int nextNumeric = 0;

            for (; closeBrace < tokens.Count && depth > 0; closeBrace++)
            {
                var t = tokens[closeBrace];
                if (t.Text == "{") { depth++; continue; }
                if (t.Text == "}")
                {
                    depth--;
                    if (depth == 0)
                    {
                        if (curKey != null)
                        {
                            var expr = readingVal ? valSb.ToString().Trim() : nextNumeric.ToString();
                            entries.Add((curKey, expr));
                        }
                        break;
                    }
                    continue;
                }
                if (t.Text == ",")
                {
                    if (curKey != null)
                    {
                        var expr = readingVal ? valSb.ToString().Trim() : nextNumeric.ToString();
                        if (int.TryParse(expr, out int num)) nextNumeric = num + 1;
                        else if (!readingVal) nextNumeric++;
                        entries.Add((curKey, expr));
                    }
                    curKey = null;
                    valSb.Clear();
                    readingVal = false;
                    continue;
                }
                if (t.Text == "=" && curKey != null && !readingVal)
                {
                    readingVal = true;
                    continue;
                }
                if (readingVal)
                {
                    if (t.Kind != TokKind.Comment) valSb.Append(t.Text);
                }
                else if (curKey == null && t.Kind == TokKind.Word)
                {
                    curKey = t.Text;
                }
            }

            sb.Append("var ").Append(enumName).Append("; (function(").Append(enumName).Append(") { ");
            foreach (var (k, v) in entries)
            {
                bool isStringVal = v.StartsWith("\"") || v.StartsWith("'");
                if (isStringVal)
                    sb.Append(enumName).Append("[\"").Append(k).Append("\"] = ").Append(v).Append("; ");
                else
                    sb.Append(enumName).Append("[").Append(enumName).Append("[\"").Append(k).Append("\"] = ").Append(v).Append("] = \"").Append(k).Append("\"; ");
            }
            sb.Append("})(").Append(enumName).Append(" || (").Append(enumName).Append(" = {}));");

            return closeBrace + 1;
        }

        private static Tok? NextSignificant(List<Tok> tokens, int from)
        {
            int idx = NextSignificantIndex(tokens, from);
            return idx >= 0 ? tokens[idx] : (Tok?)null;
        }

        private static int NextSignificantIndex(List<Tok> tokens, int from)
        {
            for (int j = from; j < tokens.Count; j++)
                if (!tokens[j].IsTrivia) return j;
            return -1;
        }

        private static int PrevSignificantIndex(List<Tok> tokens, int from)
        {
            for (int j = from; j >= 0; j--)
                if (!tokens[j].IsTrivia) return j;
            return -1;
        }

        private static List<Tok> Tokenize(string src)
        {
            var list = new List<Tok>();
            int i = 0;
            int n = src.Length;

            while (i < n)
            {
                char c = src[i];

                if (c == '\r' || c == '\n')
                {
                    int start = i;
                    if (c == '\r' && i + 1 < n && src[i + 1] == '\n') i += 2;
                    else i++;
                    list.Add(new Tok(TokKind.Newline, src.Substring(start, i - start)));
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    int start = i;
                    while (i < n && src[i] != '\r' && src[i] != '\n' && char.IsWhiteSpace(src[i])) i++;
                    list.Add(new Tok(TokKind.Whitespace, src.Substring(start, i - start)));
                    continue;
                }

                if (c == '/' && i + 1 < n && src[i + 1] == '/')
                {
                    int start = i;
                    i += 2;
                    while (i < n && src[i] != '\r' && src[i] != '\n') i++;
                    list.Add(new Tok(TokKind.Comment, src.Substring(start, i - start)));
                    continue;
                }

                if (c == '/' && i + 1 < n && src[i + 1] == '*')
                {
                    int start = i;
                    i += 2;
                    while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/')) i++;
                    if (i + 1 < n) i += 2;
                    list.Add(new Tok(TokKind.Comment, src.Substring(start, i - start)));
                    continue;
                }

                if (c == '\'' || c == '"')
                {
                    int start = i;
                    char q = c;
                    i++;
                    while (i < n)
                    {
                        if (src[i] == '\\') { i += 2; continue; }
                        if (src[i] == q) { i++; break; }
                        i++;
                    }
                    list.Add(new Tok(TokKind.String, src.Substring(start, i - start)));
                    continue;
                }

                if (c == '`')
                {
                    int start = i;
                    i++;
                    while (i < n)
                    {
                        if (src[i] == '\\') { i += 2; continue; }
                        if (src[i] == '`') { i++; break; }
                        i++;
                    }
                    list.Add(new Tok(TokKind.Template, src.Substring(start, i - start)));
                    continue;
                }

                if (c == '/' && IsRegexStart(list))
                {
                    int start = i;
                    i++;
                    bool inClass = false;
                    while (i < n)
                    {
                        if (src[i] == '\\') { i += 2; continue; }
                        if (src[i] == '[') inClass = true;
                        else if (src[i] == ']') inClass = false;
                        else if (src[i] == '/' && !inClass) { i++; break; }
                        else if (src[i] == '\n') break;
                        i++;
                    }
                    while (i < n && char.IsLetter(src[i])) i++;
                    list.Add(new Tok(TokKind.Regex, src.Substring(start, i - start)));
                    continue;
                }

                if (char.IsLetter(c) || c == '_' || c == '$')
                {
                    int start = i;
                    while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_' || src[i] == '$')) i++;
                    list.Add(new Tok(TokKind.Word, src.Substring(start, i - start)));
                    continue;
                }

                if (char.IsDigit(c))
                {
                    int start = i;
                    while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '.' || src[i] == '_')) i++;
                    list.Add(new Tok(TokKind.Number, src.Substring(start, i - start)));
                    continue;
                }

                // Multi-char symbols
                if (i + 2 < n)
                {
                    string s3 = src.Substring(i, 3);
                    if (s3 == "===" || s3 == "!==")
                    {
                        list.Add(new Tok(TokKind.Symbol, s3));
                        i += 3;
                        continue;
                    }
                }
                if (i + 1 < n)
                {
                    string s2 = src.Substring(i, 2);
                    if (s2 == "=>" || s2 == "==" || s2 == "!=" || s2 == "&&" || s2 == "||" || s2 == "<=" || s2 == ">=")
                    {
                        list.Add(new Tok(TokKind.Symbol, s2));
                        i += 2;
                        continue;
                    }
                }

                list.Add(new Tok(TokKind.Symbol, src.Substring(i, 1)));
                i++;
            }

            return list;
        }

        private static bool IsRegexStart(List<Tok> list)
        {
            for (int j = list.Count - 1; j >= 0; j--)
            {
                if (list[j].IsTrivia) continue;
                var t = list[j];
                if (t.Kind == TokKind.Word)
                    return t.Text == "return" || t.Text == "typeof" || t.Text == "throw" || t.Text == "case" || t.Text == "in";
                return t.Text != ")" && t.Text != "]" && t.Kind != TokKind.Number;
            }
            return true;
        }
    }
}
