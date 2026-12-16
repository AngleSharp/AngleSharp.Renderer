namespace AngleSharp.Renderer;

using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;

/// <summary>
/// The elements that rules style otherwise than in the last layout, when it is the rules that
/// changed (a style sheet added by a script) or a class of an element with much in it (e.g. of the
/// root element or the body). Pages do both all the time, also long after they are shown, and only
/// few elements look different by it, if any: those the rules match, which are found from the
/// selectors instead of styling and laying out all of the document again.
/// </summary>
public sealed partial class HtmlRenderer
{
    private static readonly Regex s_classSelectors = new(@"\.((?:[\w-]|[^\x00-\x7F]|\\(?:[0-9a-fA-F]{1,6}\s?|[^0-9a-fA-F]))+)", RegexOptions.CultureInvariant);

    // the classes a selector (list) mentions anywhere, also in an argument
    private static IEnumerable<string> GetMentionedClasses(string selector) =>
        s_classSelectors.Matches(selector).Select(static match => Unescape(match.Groups[1].Value));

    private static string Unescape(string name) => !name.Contains('\\') ? name : Regex.Replace(name, @"\\(?:([0-9a-fA-F]{1,6})\s?|(.))", static match =>
        !match.Groups[1].Success ? match.Groups[2].Value :
            Rune.TryCreate(int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture), out var rune) ? rune.ToString() : "\uFFFD");

    /// <summary>The selectors of the rules of a layout by the classes they mention.</summary>
    private sealed class ClassRules
    {
        // kept with a selector, as what else is told by it (see SiblingSelectors)
        private static readonly ConditionalWeakTable<ISelector, (string Selector, string[] Classes)[]> s_mentions = new();

        private readonly Dictionary<string, List<(ICssStyleRule Rule, string Selector)>> _rules;

        public ClassRules(IStyleCollection styles, bool ignoresCase)
        {
            _rules = new(ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var rule in styles)
            {
                // (nested rules are no rules of the collection)
                HasOuterSelectors |= rule.Rules.Length > 0;

                for (var parent = rule.Parent; parent is not null; parent = parent.Parent)
                {
                    HasOuterSelectors |= parent is ICssScopeRule;
                }

                foreach (var (selector, classes) in rule.Selector is { } parsed ? s_mentions.GetValue(parsed, _ => Split(rule)) : Split(rule))
                {
                    foreach (var name in classes)
                    {
                        if (!_rules.TryGetValue(name, out var mentions))
                        {
                            _rules[name] = mentions = [];
                        }

                        mentions.Add((rule, selector));
                    }
                }
            }
        }

        /// <summary>Gets if a rule asks for more than its selector tells: one nested in another, or in a scope.</summary>
        public bool HasOuterSelectors { get; }

        public IReadOnlyList<(ICssStyleRule Rule, string Selector)> Get(string name) => _rules.GetValueOrDefault(name) ?? [];

        private static (string Selector, string[] Classes)[] Split(ICssStyleRule rule) =>
            StateCompound.SplitTopLevel(rule.SelectorText ?? string.Empty)
                .Select(static selector => (selector.Trim(), GetMentionedClasses(selector).Distinct().ToArray()))
                .Where(static mention => mention.Item2.Length > 0)
                .ToArray();
    }

    /// <summary>
    /// A selector matching every element the original one matches before or after a change of
    /// classes, but as few others as possible: what the change may turn is left out.
    /// </summary>
    /// <param name="Compounds">The compounds (without the pseudo-element of the last one) with the combinators after them.</param>
    /// <param name="Mentions">The indices of the compounds asking for a changed class.</param>
    /// <param name="IsAnywhere">If an argument relates the element to others with the class (e.g. <c>:not(.a *)</c>).</param>
    /// <param name="PseudoElement">The name of the pseudo-element styled, if any.</param>
    private sealed record RelaxedSelector(IReadOnlyList<(string Text, char Combinator)> Compounds, IReadOnlyList<int> Mentions, bool IsAnywhere, string? PseudoElement)
    {
        public string Text { get; } = string.Concat(Compounds.Select((compound, index) =>
            index == Compounds.Count - 1 ? compound.Text : compound.Text + (compound.Combinator == ' ' ? " " : $" {compound.Combinator} ")));

        /// <summary>Gets if it only matches what is inside of the elements its first compounds match.</summary>
        public bool IsInside => !IsAnywhere && !Compounds.Take(Compounds.Count - 1).Any(static compound => compound.Combinator is '+' or '~');

        /// <param name="selector">The selector (no list).</param>
        /// <param name="changed">The classes added or removed, or null to only take off the pseudo-element.</param>
        /// <param name="removed">The classes removed from any element.</param>
        /// <returns>The selector, or null if it cannot be told what the change does.</returns>
        public static RelaxedSelector? Create(string selector, IReadOnlySet<string>? changed, IReadOnlySet<string> removed)
        {
            var compounds = new List<(string, char)>();
            var mentions = new List<int>();
            var isAnywhere = false;
            string? pseudoElement = null;
            var parts = StateCompound.SplitComplex(selector);
            // what matched before may not be told from what else changed with it (e.g. an attribute):
            // only the tags, ids and other classes are asked for
            var isLoose = changed is not null && (selector.Contains(":not(", StringComparison.OrdinalIgnoreCase) || GetMentionedClasses(selector).Any(removed.Contains));

            foreach (var (text, combinator) in parts)
            {
                if (Relax(text) is not { } relaxed || (pseudoElement is not null && compounds.Count < parts.Count - 1))
                {
                    return null;
                }

                compounds.Add((relaxed.Length == 0 ? "*" : relaxed, combinator));
            }

            // e.g. `.a > ::before`
            return compounds.Count == 0 ? null : new RelaxedSelector(compounds, mentions, isAnywhere, pseudoElement);

            string? Relax(string text)
            {
                var result = new StringBuilder();

                for (var i = 0; i < text.Length; i++)
                {
                    var c = text[i];

                    switch (c)
                    {
                        // a nested rule, or one of a shadow tree
                        case '&':
                            return null;
                        case '\\' when i + 1 < text.Length:
                            result.Append(c).Append(text[++i]);
                            break;
                        case '[':
                            var close = FindEnd(text, i);

                            if (!isLoose)
                            {
                                result.Append(text, i, close - i + 1);
                            }

                            i = close;
                            break;
                        case '.' when s_classSelectors.Match(text, i) is { Success: true } match && match.Index == i:
                            if (changed?.Contains(Unescape(match.Groups[1].Value)) == true)
                            {
                                mentions.Add(compounds.Count);

                                if (removed.Contains(Unescape(match.Groups[1].Value)))
                                {
                                    i += match.Length - 1;
                                    break;
                                }
                            }

                            result.Append(match.Value);
                            i += match.Length - 1;
                            break;
                        case ':':
                            var isPseudoElement = i + 1 < text.Length && text[i + 1] == ':';
                            var start = isPseudoElement ? i + 2 : i + 1;
                            var end = start;

                            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '-' or '_'))
                            {
                                end++;
                            }

                            var name = text[start..end].ToLowerInvariant();

                            if (isPseudoElement || name is "before" or "after" or "first-line" or "first-letter")
                            {
                                pseudoElement = name;
                                return name is "part" or "slotted" or "first-line" or "first-letter" ? null : result.ToString();
                            }

                            var arguments = string.Empty;
                            var last = end - 1;

                            if (end < text.Length && text[end] == '(')
                            {
                                last = FindEnd(text, end);
                                arguments = text[(end + 1)..Math.Max(end + 1, last)];
                            }

                            // (the argument of :has() is serialized relative to `:scope`)
                            var isRelational = name is "has" || arguments.Contains(":has(", StringComparison.OrdinalIgnoreCase);

                            if (name is "host" or "host-context" or "scope" || !isRelational && arguments.Contains(":scope", StringComparison.OrdinalIgnoreCase))
                            {
                                return null;
                            }

                            i = last;

                            if (changed is not null)
                            {
                                var isMentioned = GetMentionedClasses(arguments).Any(changed.Contains);

                                if (isMentioned || isLoose || StateCompound.MentionsState(name) || StateCompound.MentionsState(arguments))
                                {
                                    if (isMentioned)
                                    {
                                        // e.g. `:nth-child(2 of .a)`, which the siblings are counted by
                                        if (name is not ("is" or "where" or "not" or "has" or "matches" or "any" or "-webkit-any" or "-moz-any"))
                                        {
                                            return null;
                                        }

                                        mentions.Add(compounds.Count);
                                        isAnywhere |= isRelational || StateCompound.SplitTopLevel(arguments).Any(static argument => StateCompound.SplitComplex(argument.Trim()).Count > 1);
                                    }

                                    break;
                                }
                            }

                            result.Append(':').Append(name);

                            if (arguments.Length > 0)
                            {
                                result.Append('(').Append(arguments).Append(')');
                            }

                            break;
                        default:
                            result.Append(c);
                            break;
                    }
                }

                return result.ToString();
            }

            // the index of the bracket closing the one at the index
            static int FindEnd(string text, int index)
            {
                var depth = 0;
                var quote = '\0';

                for (var i = index; i < text.Length; i++)
                {
                    var c = text[i];

                    if (c == '\\')
                    {
                        i++;
                    }
                    else if (quote != '\0')
                    {
                        quote = c == quote ? '\0' : quote;
                    }
                    else if (c is '"' or '\'')
                    {
                        quote = c;
                    }
                    else if (c is '(' or '[')
                    {
                        depth++;
                    }
                    else if (c is ')' or ']' && --depth == 0)
                    {
                        return i;
                    }
                }

                return text.Length - 1;
            }
        }
    }

    internal sealed partial class LayoutSnapshot
    {
        // how many elements are worth looking at one by one, before a full layout is cheaper
        private const int MaxRestyledByRules = 300;
        // with how many elements laying out a box again is cheap enough not to look for what changed in it
        private const int MaxElementsLaidOutForAClass = 200;

        // the style sheets of the layout with the number of their rules, which the ones added since are told by
        private readonly Dictionary<IStyleSheet, int> _styleSheets = new(ReferenceEqualityComparer.Instance);
        // if the style sheets changed by the records of the current update are taken in
        private bool _takesStyleSheets;
        private ClassRules? _classRules;

        /// <summary>What the rules of the current update style anew, with the document as it is now.</summary>
        private sealed class RestyledElements
        {
            private readonly IDocument _document;
            private readonly Dictionary<string, List<IElement>> _ids = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<IElement>> _classes;
            private readonly Dictionary<string, List<IElement>> _tags = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<IElement> _all = [];

            public RestyledElements(IDocument document, bool ignoresCase)
            {
                _document = document;
                _classes = new(ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            }

            /// <summary>Gets the elements, with if the styles of their descendants may have changed, too.</summary>
            public Dictionary<IElement, bool> Elements { get; } = new(ReferenceEqualityComparer.Instance);

            /// <summary>Gets the elements to lay out again whatever their style is (e.g. for their placeholder).</summary>
            public HashSet<IElement> LaidOut { get; } = new(ReferenceEqualityComparer.Instance);

            /// <summary>Gets the elements in document order: one before those in it.</summary>
            public IEnumerable<(IElement Element, bool ReachesDescendants)> GetInOrder()
            {
                var ordered = Elements.Keys.ToList();

                if (ordered.Count > 1)
                {
                    ordered.Sort(static (first, second) => ReferenceEquals(first, second) ? 0 : first.CompareDocumentPosition(second).HasFlag(DocumentPositions.Following) ? -1 : 1);
                }

                return ordered.Select(element => (element, Elements[element]));
            }

            /// <summary>Gets the elements that may match a compound, by the rarest of what it asks for.</summary>
            public IReadOnlyList<IElement> GetCandidates(string compound)
            {
                if (_all.Count == 0)
                {
                    foreach (var element in _document.DocumentElement.DescendantsAndSelf<IElement>())
                    {
                        _all.Add(element);
                        Add(_tags, element.LocalName, element);

                        if (element.Id is { Length: > 0 } id)
                        {
                            Add(_ids, id, element);
                        }

                        if (element.HasAttribute("class"))
                        {
                            foreach (var name in element.ClassList)
                            {
                                Add(_classes, name, element);
                            }
                        }
                    }
                }

                if (CompoundKeys.Parse(compound) is not { } keys)
                {
                    return _all;
                }

                IReadOnlyList<IElement> candidates = _all;

                foreach (var (index, names) in new[] { (_ids, keys.Ids), (_classes, keys.Classes), (_tags, keys.Tag is { } tag ? [tag] : new List<string>()) })
                {
                    foreach (var name in names)
                    {
                        if (!index.TryGetValue(name, out var found))
                        {
                            return [];
                        }

                        candidates = found.Count < candidates.Count ? found : candidates;
                    }
                }

                return candidates;

                static void Add(Dictionary<string, List<IElement>> index, string key, IElement element)
                {
                    if (!index.TryGetValue(key, out var elements))
                    {
                        index[key] = elements = [];
                    }

                    if (elements.Count == 0 || !ReferenceEquals(elements[^1], element))
                    {
                        elements.Add(element);
                    }
                }
            }
        }

        /// <summary>
        /// Takes in the rules of style sheets added since the layout, if all of its own are still
        /// there (and in the same order), finding the elements they match. What isn't a style of
        /// elements (e.g. a font, or a cascade layer, which may reorder all rules) needs a full layout.
        /// </summary>
        private bool TryTakeStyleSheets(IWindow window, RestyledElements restyled)
        {
            if (_context.StyleCollection is not { } before || _context.ShadowStyleCollections is { IsEmpty: false })
            {
                return false;
            }

            var after = window.GetStyleCollection(_renderDevice);
            var added = new List<ICssStyleRule>();
            var animations = new HashSet<string>(StringComparer.Ordinal);

            using (var rules = before.GetEnumerator())
            {
                var hasNext = rules.MoveNext();

                foreach (var rule in after)
                {
                    if (hasNext && ReferenceEquals(rules.Current, rule))
                    {
                        hasNext = rules.MoveNext();
                    }
                    else
                    {
                        added.Add(rule);
                    }
                }

                if (hasNext)
                {
                    return false;
                }
            }

            // what is no rule of the collection (e.g. keyframes) is only known to be as it was by its sheet
            var sheets = _document.StyleSheets.Where(sheet => !_styleSheets.ContainsKey(sheet)).ToList();

            if (_document.StyleSheets.Count(sheet => _styleSheets.TryGetValue(sheet, out var count) && count == GetRuleCount(sheet)) != _styleSheets.Count ||
                !sheets.All(sheet => sheet is ICssStyleSheet css && OnlyStylesElements(css.Rules)) ||
                !added.All(rule => sheets.Contains(rule.Owner)))
            {
                return false;
            }

            // an animation waiting for its keyframes (or given others) starts
            if (animations.Count > 0 && (before.Any(rule => rule.Style.GetPropertyValue("animation-name") is { Length: > 0 } names && animations.Any(names.Contains)) ||
                _document.QuerySelector("[style*=animation]") is not null))
            {
                return false;
            }

            foreach (var rule in added)
            {
                // (a selector that isn't known, e.g. `button::-moz-focus-inner`, matches nothing)
                if (string.IsNullOrEmpty(rule.SelectorText))
                {
                    continue;
                }

                foreach (var selector in StateCompound.SplitTopLevel(rule.SelectorText))
                {
                    if (RelaxedSelector.Create(selector.Trim(), null, s_noClasses) is not { } relaxed || !TryAddMatches(rule, relaxed, null, restyled))
                    {
                        return false;
                    }
                }
            }

            AddStyleSheets(sheets);
            _context.ReplaceStyleCollection(after);

            if (_pass.StyleCollections.ContainsKey(window))
            {
                _pass.StyleCollections[window] = after;
            }

            // what was found in the rules before
            _siblingSelectors = null;
            _hasStructuralCompounds = false;
            _structuralGroups = null;
            _attributeRules.Clear();
            _stateMentions.Clear();
            _classRules = null;

            foreach (var compound in GetSiblingSelectors().RelationalCompounds.Where(compound => !_relationalMatches.Exists(known => known.Compound == compound)))
            {
                _relationalMatches.Add((compound, TryQuerySelectorAll(_document, compound)));
            }

            return true;

            bool OnlyStylesElements(IEnumerable<ICssRule> rules)
            {
                foreach (var rule in rules)
                {
                    switch (rule)
                    {
                        case ICssStyleRule { Rules.Length: 0 }:
                        case ICssMediaRule media when OnlyStylesElements(media.Rules):
                        case ICssSupportsRule supports when OnlyStylesElements(supports.Rules):
                            break;
                        case ICssKeyframesRule keyframes:
                            animations.Add(keyframes.Name);
                            break;
                        default:
                            return false;
                    }
                }

                return true;
            }
        }

        private void AddStyleSheets(IEnumerable<IStyleSheet> sheets)
        {
            foreach (var sheet in sheets)
            {
                _styleSheets[sheet] = GetRuleCount(sheet);
            }
        }

        private static int GetRuleCount(IStyleSheet sheet) => sheet is ICssStyleSheet css ? css.Rules.Length : 0;

        private static readonly HashSet<string> s_noClasses = [];

        // what the rule declares for an element styles its descendants, or itself only (see StateCompound.ReachesDescendants)
        private static bool ReachesDescendants(ICssStyleRule rule) => rule.Style.Any(static property =>
            property.Name.StartsWith("--", StringComparison.Ordinal) || property.Name is "all" || (property.CanBeInherited && !IsComparedInChildren(property.Name)));

        // adds the elements the selector matches (in the given one only), false if that can't be told or they are too many
        private bool TryAddMatches(ICssStyleRule rule, RelaxedSelector selector, IElement? scope, RestyledElements restyled)
        {
            foreach (var candidate in restyled.GetCandidates(selector.Compounds[^1].Text))
            {
                if (scope is not null && !scope.Contains(candidate))
                {
                    continue;
                }

                if (TryMatches(candidate, selector.Text) is not { } isMatch)
                {
                    return false;
                }

                if (!isMatch)
                {
                    continue;
                }

                switch (selector.PseudoElement)
                {
                    // painted over the frame, with the rules as they are then
                    case "selection":
                        break;
                    case null or "before" or "after":
                        restyled.Elements[candidate] = restyled.Elements.GetValueOrDefault(candidate) || selector.PseudoElement is not null || ReachesDescendants(rule);
                        break;
                    default:
                        restyled.LaidOut.Add(candidate);
                        break;
                }

                if (restyled.Elements.Count + restyled.LaidOut.Count > MaxRestyledByRules)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Finds what the classes an element got or lost since the layout style: nothing, if no
        /// rule mentions them, else the elements matching with or without them. A box with little
        /// in it is laid out again instead, as is one whose rules cannot be told apart.
        /// </summary>
        /// <param name="element">The element.</param>
        /// <param name="before">Its class attribute in the layout.</param>
        /// <param name="classes">All classes changed by the current update.</param>
        /// <param name="restyled">Takes the elements found.</param>
        private bool TryRestyleByClass(IElement element, string? before, (IReadOnlySet<string> Changed, IReadOnlySet<string> Removed) classes, RestyledElements restyled)
        {
            if (_context.StyleCollection is not { } styles || _context.ShadowStyleCollections is { IsEmpty: false } || element is AngleSharp.Svg.Dom.ISvgElement ||
                element.ShadowRoot is not null || element.GetRoot() is not IDocument)
            {
                return false;
            }

            var after = element.GetAttribute("class");

            if (IsStyledByAttributeChange(element, "class", before, after))
            {
                return false;
            }

            _classRules ??= new ClassRules(styles, _context.IsQuirksMode);

            if (_classRules.HasOuterSelectors)
            {
                return false;
            }

            var rules = GetClassChanges(before, after).SelectMany(change => _classRules.Get(change.Name)).Distinct().ToList();

            if (rules.Count == 0)
            {
                return true;
            }

            if (IsConfinedAttributeChange(element, "class", before) && FindLayoutRoot(element) is { } root && root.DescendantsAndSelf<IElement>().Take(MaxElementsLaidOutForAClass + 1).Count() <= MaxElementsLaidOutForAClass)
            {
                return false;
            }

            foreach (var (rule, selector) in rules)
            {
                if (RelaxedSelector.Create(selector, classes.Changed, classes.Removed) is not { } relaxed)
                {
                    return false;
                }

                // the element is not one the rule asks for the class (e.g. `.menu.open a`, and it is no menu)
                if (!relaxed.IsAnywhere && relaxed.Mentions.All(index => TryMatches(element, relaxed.Compounds[index].Text) == false))
                {
                    continue;
                }

                if (!TryAddMatches(rule, relaxed, relaxed.IsInside ? element : null, restyled))
                {
                    return false;
                }
            }

            return true;
        }

        // the elements whose classes changed (with what they were in the layout), and the classes
        private (Dictionary<IElement, (string? Before, bool? IsTaken)> Elements, HashSet<string> Changed, HashSet<string> Removed) GetChangedClasses(IReadOnlyList<IMutationRecord> records)
        {
            var elements = new Dictionary<IElement, (string? Before, bool? IsTaken)>(ReferenceEqualityComparer.Instance);
            var changed = new HashSet<string>(_context.IsQuirksMode ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var removed = new HashSet<string>(changed.Comparer);

            foreach (var record in records)
            {
                if (record is { Type: "attributes", AttributeName: "class", Target: IElement element } && elements.TryAdd(element, (record.PreviousValue, null)))
                {
                    foreach (var (name, isRemoved) in GetClassChanges(record.PreviousValue, element.GetAttribute("class")))
                    {
                        changed.Add(name);

                        if (isRemoved)
                        {
                            removed.Add(name);
                        }
                    }
                }
            }

            return (elements, changed, removed);
        }

        // what a `:has()` matched before is compared with what it matches once its content changes
        private void UpdateRelationalMatches(IReadOnlySet<string> changedClasses)
        {
            for (var index = 0; index < _relationalMatches.Count; index++)
            {
                var (compound, matches) = _relationalMatches[index];

                if (matches is not null && GetMentionedClasses(compound).Any(changedClasses.Contains))
                {
                    _relationalMatches[index] = (compound, TryQuerySelectorAll(_document, compound));
                }
            }
        }

        // the classes in one of the values of the attribute only
        private static IEnumerable<(string Name, bool IsRemoved)> GetClassChanges(string? before, string? after)
        {
            var old = (before ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var current = (after ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return old.Except(current).Select(static name => (name, true)).Concat(current.Except(old).Select(static name => (name, false)));
        }

        [Flags]
        private enum EndKind
        {
            None = 0,
            Empty = 1,
            LastChild = 2,
            LastOfType = 4,
            AnyChild = 8,
            AnyOfType = 16,
        }

        /// <summary>
        /// A selector up to a compound asking for where an element is from the end of its siblings
        /// (e.g. <c>.menu > li:last-child</c>), without the pseudo-classes of that compound.
        /// </summary>
        private sealed record EndSelector(string Text, CompoundKeys? Keys, EndKind Kind)
        {
            private static readonly (string Name, EndKind Kind)[] s_kinds =
            [
                (":last-child", EndKind.LastChild), (":only-child", EndKind.LastChild), (":last-of-type", EndKind.LastOfType), (":only-of-type", EndKind.LastOfType),
                (":nth-last-child", EndKind.AnyChild), (":nth-last-of-type", EndKind.AnyOfType), (":empty", EndKind.Empty),
            ];

            // kept with a selector, as what else is told by it (null if it isn't known what it asks for)
            private static readonly ConditionalWeakTable<ISelector, EndSelector[]?> s_selectors = new();

            public static List<EndSelector>? Collect(IEnumerable<ICssStyleRule> rules)
            {
                var result = new Dictionary<(string, EndKind), EndSelector>();
                return Add(rules) ? result.Values.ToList() : null;

                bool Add(IEnumerable<ICssStyleRule> rules)
                {
                    foreach (var rule in rules)
                    {
                        if ((rule.Selector is { } parsed ? s_selectors.GetValue(parsed, _ => Find(rule.SelectorText)) : Find(rule.SelectorText)) is not { } found)
                        {
                            return false;
                        }

                        foreach (var selector in found)
                        {
                            result.TryAdd((selector.Text, selector.Kind), selector);
                        }

                        // (what a nested rule asks for around it is not looked at)
                        if (rule.Rules.Length > 0 && !Add(rule.Rules.OfType<ICssStyleRule>()))
                        {
                            return false;
                        }
                    }

                    return true;
                }
            }

            private static EndSelector[]? Find(string? list)
            {
                if (string.IsNullOrEmpty(list) || !s_kinds.Any(kind => list.Contains(kind.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return [];
                }

                var result = new List<EndSelector>();

                foreach (var complex in StateCompound.SplitTopLevel(list))
                {
                    var before = string.Empty;

                    foreach (var (text, combinator) in StateCompound.SplitComplex(complex.Trim()))
                    {
                        var kind = s_kinds.Aggregate(EndKind.None, (kinds, item) => text.Contains(item.Name, StringComparison.OrdinalIgnoreCase) ? kinds | item.Kind : kinds);

                        if (kind != EndKind.None)
                        {
                            // in an argument it may be another element that has to be the last one, e.g. `:not(li:last-child *)`
                            if (before.Contains('&') || text.Contains('&') ||
                                StateCompound.GetFunctions(text).Any(function => s_kinds.Any(item => function.Arguments.Contains(item.Name, StringComparison.OrdinalIgnoreCase)) &&
                                    (function.Name is "has" || StateCompound.SplitTopLevel(function.Arguments).Any(static argument => StateCompound.SplitComplex(argument.Trim()).Count > 1))))
                            {
                                return null;
                            }

                            var compound = StructuralCompound.StripPseudo(text) is { Length: > 0 } stripped ? stripped : "*";
                            result.Add(new EndSelector(before + compound, CompoundKeys.Parse(compound), kind));
                        }

                        before += combinator is ' ' ? text + " " : $"{text} {combinator} ";
                    }
                }

                return result.ToArray();
            }
        }

        // the elements that match otherwise by their place among their siblings since the layout
        private readonly HashSet<IElement> _structuralChanges = new(ReferenceEqualityComparer.Instance);
        private (IStyleCollection? Styles, List<EndSelector>? Selectors) _endSelectors;

        /// <summary>
        /// Finds the elements that selectors matching by siblings (or by having children) match
        /// otherwise now that children were added to or removed from the parent: for those at its
        /// end, only elements asked for how far they are from the end, else none may at all.
        /// </summary>
        /// <returns>False if it isn't known.</returns>
        private bool TryFindStructuralChanges(IMutationRecord record, IElement parent, List<IElement> removed)
        {
            // `:has()` looking at the siblings after an element (its content is another matter, see KeepsRelationalMatches)
            foreach (var (compound, matches) in _relationalMatches)
            {
                if ((compound.Contains('+') || compound.Contains('~')) &&
                    (matches is null || parent.Children.Any(child => _pass.Nodes.ContainsKey(child) && TryMatches(child, compound) != matches.Contains(child))))
                {
                    return false;
                }
            }

            var changed = new HashSet<IElement>(removed.Concat(record.Added?.OfType<IElement>() ?? []), ReferenceEqualityComparer.Instance);

            if (changed.Count == 0)
            {
                return true;
            }

            for (var next = record.NextSibling; next is not null; next = next.NextSibling)
            {
                if (!ReferenceEquals(next.Parent, parent) || next is IElement element && !changed.Contains(element))
                {
                    return KeepsStructuralMatches(parent, removed);
                }
            }

            if (_context.StyleCollection is not { } styles)
            {
                return KeepsStructuralMatches(parent, removed);
            }

            if (!ReferenceEquals(_endSelectors.Styles, styles))
            {
                _endSelectors = (styles, EndSelector.Collect(styles));
            }

            if (_endSelectors.Selectors is not { } selectors)
            {
                return false;
            }

            var others = parent.Children.Where(child => !changed.Contains(child)).ToList();
            var isEmptied = others.Count == 0 && !parent.ChildNodes.Any(static node => node is IText { Length: > 0 });
            var lastOfTypes = changed.Select(static element => element.LocalName).Distinct().Select(name => others.FindLast(other => other.LocalName == name)).OfType<IElement>().ToList();

            foreach (var selector in selectors)
            {
                if (selector.Kind.HasFlag(EndKind.Empty) && isEmptied && MayMatch(parent, selector))
                {
                    return false;
                }

                IEnumerable<IElement> candidates = selector.Kind.HasFlag(EndKind.AnyChild) ? others
                    : selector.Kind.HasFlag(EndKind.AnyOfType) ? others.Where(other => changed.Any(element => element.LocalName == other.LocalName)) : [];

                if (selector.Kind.HasFlag(EndKind.LastChild) && others.Count > 0)
                {
                    candidates = candidates.Append(others[^1]);
                }

                if (selector.Kind.HasFlag(EndKind.LastOfType))
                {
                    candidates = candidates.Concat(lastOfTypes);
                }

                _structuralChanges.UnionWith(candidates.Where(candidate => MayMatch(candidate, selector)));
            }

            return _structuralChanges.Count <= MaxRestyledByRules;

            bool MayMatch(IElement element, EndSelector selector) => selector.Keys?.Matches(element) != false && TryMatches(element, selector.Text) != false;
        }

        /// <summary>
        /// Gets the nodes that were inserted and are gone again (e.g. what jQuery tests the browser
        /// with), which the document is the same without, or null if there are none.
        /// </summary>
        private HashSet<INode>? GetTransientNodes(IReadOnlyList<IMutationRecord> records)
        {
            HashSet<INode>? known = null;
            HashSet<INode>? transient = null;

            foreach (var record in records)
            {
                if (record.Type != "childList")
                {
                    continue;
                }

                known ??= new(ReferenceEqualityComparer.Instance);

                // (a node moved was removed from where it was first)
                known.UnionWith(record.Removed ?? Enumerable.Empty<INode>());

                foreach (var node in record.Added ?? Enumerable.Empty<INode>())
                {
                    if (known.Add(node) && !IsInDocument(node) && !(node is IElement element && _pass.Nodes.ContainsKey(element)))
                    {
                        (transient ??= new(ReferenceEqualityComparer.Instance)).Add(node);
                    }
                }
            }

            return transient;
        }

        // (a shadow tree counts as one, its host is not looked at)
        private bool IsInDocument(INode node) => ReferenceEquals(node.Owner, _document) && node.GetRoot() is IDocument or IShadowRoot;

        /// <summary>
        /// Gets if the record is of nodes the document had neither in the layout nor has now. What
        /// was in it and is gone isn't: the changes made to it tell what matched before.
        /// </summary>
        private static bool IsTransient(IMutationRecord record, HashSet<INode>? transient)
        {
            if (transient is null)
            {
                return false;
            }

            for (var node = record.Target; node is not null; node = node.Parent)
            {
                if (transient.Contains(node))
                {
                    return true;
                }
            }

            return record.Type == "childList" && (record.Added?.Length ?? 0) + (record.Removed?.Length ?? 0) > 0 &&
                (record.Added ?? Enumerable.Empty<INode>()).Concat(record.Removed ?? Enumerable.Empty<INode>()).All(transient.Contains);
        }
    }
}
