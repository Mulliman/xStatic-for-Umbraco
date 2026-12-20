using System;
using System.Collections.Generic;
using System.Linq;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using XStatic.Core.Secrets;

namespace XStatic.Core.Tests.Secrets
{
    /// <summary>
    /// Property-based (fuzz) tests for secret references and the allow-list. FsCheck generates thousands of random
    /// values and patterns and checks rules that must hold for all of them. These run at deploy time on values typed
    /// into the backoffice, and the allow-list decides which environment variables and configuration keys they may
    /// read, so they have to be exact.
    /// </summary>
    public class SecretPropertyTests
    {
        // Includes '*' and '?', which can appear in a name as well as a pattern.
        private static readonly char[] NameChars = { 'A', 'b', 'X', '_', ':', '1', 'ß', 'ı', 'ﬁ', 'é', '*', '?' };
        private static readonly char[] ParserChars = { '$', '{', '}', 'e', 'n', 'v', 'c', 'o', 'f', 'i', 'g', ':', 'X', ' ' };

        private static Gen<string> StringOf(params char[] chars) =>
            Gen.Elements(chars).ArrayOf().Select(a => new string(a));

        private static Gen<string> SmallName => StringOf(NameChars).Where(s => s.Length <= 12);

        private static Gen<string> SmallPattern =>
            StringOf(NameChars.Concat(new[] { '*', '?', ' ' }).ToArray()).Where(s => s.Length <= 10);

        // Mostly a small alphabet so that matches actually happen, sometimes any string at all.
        private static Arbitrary<string> AnyName =>
            Gen.Frequency((4, SmallName), (1, ArbMap.Default.GeneratorFor<string>().Where(s => s != null))).ToArbitrary();

        private static Arbitrary<string> AnyPattern =>
            Gen.Frequency((4, SmallPattern), (1, ArbMap.Default.GeneratorFor<string>().Where(s => s != null))).ToArbitrary();

        /// <summary>A slow but obviously correct wildcard matcher to check the fast one against.</summary>
        private static bool ReferenceMatch(string name, string pattern)
        {
            var memo = new Dictionary<(int, int), bool>();

            bool Match(int n, int p)
            {
                if (memo.TryGetValue((n, p), out var cached)) return cached;

                bool result;
                if (p == pattern.Length)
                {
                    result = n == name.Length;
                }
                else if (pattern[p] == '*')
                {
                    result = Match(n, p + 1) || (n < name.Length && Match(n + 1, p));
                }
                else
                {
                    result = n < name.Length
                        && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(name[n]))
                        && Match(n + 1, p + 1);
                }

                memo[(n, p)] = result;
                return result;
            }

            return Match(0, 0);
        }

        [Property(MaxTest = 5000)]
        public Property IsMatch_AgreesWithAReferenceWildcardMatcher() =>
            Prop.ForAll(AnyName, AnyPattern, (name, pattern) =>
                SecretNamePattern.IsMatch(name, pattern) == ReferenceMatch(name, pattern));

        [Property]
        public Property IsMatch_StarMatchesEverything_AndANameMatchesItself() =>
            Prop.ForAll(AnyName, name =>
                SecretNamePattern.IsMatch(name, "*") && SecretNamePattern.IsMatch(name, name));

        [Property]
        public Property IsMatch_QuestionMarkStandsForExactlyOneCharacter() =>
            Prop.ForAll(SmallName.ToArbitrary(), name =>
                SecretNamePattern.IsMatch(name, new string('?', name.Length))
                && !SecretNamePattern.IsMatch(name, new string('?', name.Length + 1)));

        [Property]
        public Property IsAllowed_AllowsNothing_WhenTheListIsEmptyOrBlank() =>
            Prop.ForAll(AnyName, Gen.Elements("", " ", "\t", null).ArrayOf().ToArbitrary(), (name, patterns) =>
                !SecretNamePattern.IsAllowed(name, patterns) && !SecretNamePattern.IsAllowed(name, null));

        [Property(MaxTest = 2000)]
        public Property IsAllowed_AllowsANameExactlyWhenOnePatternMatches() =>
            Prop.ForAll(AnyName, AnyPattern.Generator.ArrayOf().Where(a => a.Length <= 4).ToArbitrary(), (name, patterns) =>
                (SecretNamePattern.IsAllowed(name, patterns)
                == (!string.IsNullOrEmpty(name) && patterns.Any(p => !string.IsNullOrWhiteSpace(p) && ReferenceMatch(name, p.Trim())))).Label("name=[" + Esc(name) + "] patterns=[" + string.Join("|", patterns.Select(Esc)) + "] actual=" + SecretNamePattern.IsAllowed(name, patterns)));

        private static string Esc(string s) => s == null ? "NULL" : string.Concat(s.Select(c => c < 32 || c > 126 ? "\\u" + ((int)c).ToString("x4") : c.ToString()));

        [Property(MaxTest = 5000)]
        public Property FindReferences_NeverThrows_AndOnlyReturnsWellFormedReferences() =>
            Prop.ForAll(StringOf(ParserChars).Where(s => s.Length <= 40).ToArbitrary(), value =>
                SecretReferenceParser.FindReferences(value).All(r =>
                    r.Name.Length > 0
                    && r.Name == r.Name.Trim()
                    && !r.Name.Contains('{')
                    && r.Index >= 0
                    && r.Index + r.Length <= value.Length
                    && value.Substring(r.Index, 2) == "${"
                    && value[r.Index + r.Length - 1] == '}'));

        private static readonly Gen<string> RefName =
            StringOf('A', 'z', '_', ':', '1', '-', '.').Where(s => s.Length is > 0 and <= 16);

        private static readonly Gen<string> Source = Gen.Elements("env", "config", "ENV", "Config");

        // Text between references that can't start, end or escape one.
        private static readonly Gen<string> Filler = StringOf('a', ' ', '/', ':', '@', '.', '}').Where(s => s.Length <= 8);

        private static readonly Gen<(string Before, string Source, string Name)[]> Parts =
            (from before in Filler from source in Source from name in RefName select (before, source, name))
            .ArrayOf().Where(a => a.Length <= 5);

        [Property]
        public Property FindReferences_FindsEveryReferenceWrittenIntoAValue_InOrder() =>
            Prop.ForAll(Parts.ToArbitrary(), parts =>
            {
                var value = string.Concat(parts.Select(p => $"{p.Before}${{{p.Source}:{p.Name}}}"));
                var found = SecretReferenceParser.FindReferences(value);

                return found.Count == parts.Length
                    && found.Zip(parts, (r, p) =>
                        r.Name == p.Name
                        && r.Source == (p.Source.StartsWith("env", StringComparison.OrdinalIgnoreCase)
                            ? SecretReferenceSource.EnvironmentVariable
                            : SecretReferenceSource.Configuration)).All(ok => ok);
            });

        [Property]
        public Property FindReferences_IgnoresEscapedReferences_AndReplaceWritesThemOutLiterally() =>
            Prop.ForAll(Parts.ToArbitrary(), parts =>
            {
                var escaped = string.Concat(parts.Select(p => $"{p.Before}$${{{p.Source}:{p.Name}}}"));
                var literal = string.Concat(parts.Select(p => $"{p.Before}${{{p.Source}:{p.Name}}}"));

                return SecretReferenceParser.FindReferences(escaped).Count == 0
                    && SecretReferenceParser.Replace(escaped, _ => "SECRET") == literal;
            });

        [Property]
        public Property Replace_SwapsEachReferenceForItsLookup_AndLeavesTheRestAlone() =>
            Prop.ForAll(Parts.ToArbitrary(), Filler.ToArbitrary(), (parts, tail) =>
            {
                var value = string.Concat(parts.Select(p => $"{p.Before}${{{p.Source}:{p.Name}}}")) + tail;
                var expected = string.Concat(parts.Select(p => $"{p.Before}<{p.Name}>")) + tail;

                return SecretReferenceParser.Replace(value, r => $"<{r.Name}>") == expected;
            });
    }
}
