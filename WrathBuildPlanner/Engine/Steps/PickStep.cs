using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Classes.Prerequisites;
using Kingmaker.Blueprints.Classes.Selection;
using Kingmaker.UnitLogic.Class.LevelUp;
using WrathBuildPlanner.Core;
using WrathBuildPlanner.Models;

namespace WrathBuildPlanner.Engine.Steps {
    public class PickStep : IApplyStep {
        const int MaxPasses = 80;
        readonly Func<ApplyContext, bool> interleave;

        public PickStep(Func<ApplyContext, bool> interleave = null) {
            this.interleave = interleave;
        }

        public string Name => "Picks";

        class Pending {
            public PickEntry Entry;
            public List<string> Chain;
            public int Position;
            public IFeatureSelectionItem Parent;
            public StepResult Failure;
            public bool Done;
            public bool WasAlreadySet;
            public string RoutedTo;   // the page that took the pick when the named one is not part of this level
        }

        // Second phase of a run: a pick whose page is not part of this level looks for its name on the open pages.
        bool fallback;

        public static List<PickEntry> Picks(ApplyContext context) =>
            (context.MythicRow != null ? context.MythicRow.Picks : context.Row?.Picks) ?? new List<PickEntry>();

        public void Run(ApplyContext context) {
            var pending = Picks(context).Select(e => new Pending { Entry = e, Chain = new List<string>(e.Pick) }).ToList();
            foreach (var pick in pending) {
                try {
                    Resume(context, pick);
                } catch (Exception e) {
                    Logging.Log.Engine.Error(e, $"pick '{pick.Entry.Label}': resume check failed");
                }
            }

            // Picks to a fixed point, then spells to a fixed point, and again while spells still change something.
            // Order matters: the game can drop spell picks when a feature is selected after them, and the spell
            // pass re-selects whatever is missing.
            // A page named in the build that this level does not have (an LLM calls the human bonus feat page
            // "Bonus Feat"; in the game it is a second "Feat") is tried as a bare name, but only after every pick
            // with a matching page has had its slot, so a rerouted pick never takes another pick's place.
            fallback = false;
            for (int pass = 0; pass < MaxPasses; pass++) {
                bool picked = true;
                for (int round = 0; round < MaxPasses; round++) {
                    picked = false;
                    foreach (var pick in pending.Where(p => !p.Done)) {
                        var before = SpellStep.PickedNow(context);
                        var selectedBefore = SelectedNow(context);
                        if (!Guarded(context, pick)) continue;
                        picked = true;
                        var dropped = selectedBefore.Except(SelectedNow(context)).ToList();
                        Logging.Log.Engine.Debug($"selected '{pick.Chain[pick.Position - 1]}'" + (dropped.Count > 0 ? $"; the game dropped: {string.Join(", ", dropped)}" : ""));
                        var lost = before.Except(SpellStep.PickedNow(context)).ToList();
                        if (lost.Count > 0)
                            Logging.Log.Engine.Warn($"selecting '{pick.Chain[pick.Position - 1]}' made the game drop spell picks: {string.Join(", ", lost)} (re-selected by the spell pass)");
                    }
                    if (picked) continue;
                    if (fallback || !pending.Any(p => !p.Done && p.Position == 0 && p.Entry.In != null)) break;
                    fallback = true;
                }
                bool spells = false;
                try {
                    for (int round = 0; interleave != null && round < MaxPasses && interleave(context); round++) spells = true;
                } catch (Exception e) {
                    // The spell step reports per spell from the live state; a throw here must not hide the picks.
                    Logging.Log.Engine.Error(e, "spell pass failed");
                }
                if (!spells) break;
            }

            foreach (var pick in pending) {
                if (pick.WasAlreadySet) context.Report.Steps.Add(StepResult.Already(pick.Entry.Label));
                else if (pick.Done) context.Report.Steps.Add(StepResult.Applied(pick.Entry.Label,
                    pick.RoutedTo != null ? Messages.Get("step.on_page", pick.RoutedTo) : null));
                else context.Report.Steps.Add(pick.Failure ?? StepResult.Open(pick.Entry.Label, OpenReason.SelectionMissing));
            }
        }

        // One pick failing (a modded selection that throws, a prerequisite text that throws) is recorded on
        // that pick; the others still run and are still reported.
        bool Guarded(ApplyContext context, Pending pick) {
            try {
                return TryAdvance(context, pick);
            } catch (Exception e) {
                Logging.Log.Engine.Error(e, $"pick '{pick.Entry.Label}' failed");
                pick.Failure = StepResult.Open(pick.Entry.Label, OpenReason.InternalError, e.Message);
                return false;
            }
        }

        // Links of the chain that are already selected in this level are skipped, so a second apply (or a pick the
        // player made by hand) is reported as set instead of as a missing selection.
        static void Resume(ApplyContext context, Pending pick) {
            int matched = Selected(context, pick.Entry.In, pick.Chain, out var last);
            if (matched == 0 && pick.Chain.Count == 1 && NameMatcher.TrySplitParenChain(pick.Chain[0], out string head, out string tail)) {
                var split = new List<string> { head, tail };
                int splitMatched = Selected(context, pick.Entry.In, split, out var splitLast);
                if (splitMatched > 0) {
                    pick.Chain = split;
                    matched = splitMatched;
                    last = splitLast;
                }
            }
            // A pick an earlier Apply rerouted: its named page is not part of this level, so look on every page.
            if (matched == 0 && pick.Entry.In != null && !AnySelected(context, pick.Entry.In))
                matched = Selected(context, null, pick.Chain, out last);
            if (matched == 0) return;
            pick.Position = matched;
            pick.Parent = last;
            if (matched >= pick.Chain.Count) {
                pick.Done = true;
                pick.WasAlreadySet = true;
            }
        }

        // How many leading links of the chain are selected already, and the item of the last one.
        static int Selected(ApplyContext context, string scope, List<string> chain, out IFeatureSelectionItem last) {
            last = null;
            var selected = context.State.Selections.Where(s => s.Selected && s.SelectedItem != null).ToList();
            int matched = 0;
            foreach (string name in chain) {
                IEnumerable<FeatureSelectionState> pool;
                if (matched > 0) {
                    var parent = last;
                    pool = selected.Where(s => ReferenceEquals(s.Selection, parent.Feature));
                } else if (scope != null) {
                    var outcome = NameMatcher.Match(scope, selected.Select(GameNames.OfSelection).ToList());
                    if (outcome.Kind == MatchKind.None) return 0;
                    pool = outcome.Kind == MatchKind.Unique
                        ? new List<FeatureSelectionState> { (FeatureSelectionState)outcome.Match.Tag }
                        : outcome.Tied.Select(t => (FeatureSelectionState)t.Tag).ToList();
                } else {
                    pool = selected;
                }
                var hit = pool.FirstOrDefault(s =>
                    NameMatcher.Match(name, new List<NameCandidate> { GameNames.OfItem(s.SelectedItem) }).Kind == MatchKind.Unique);
                if (hit == null) break;
                last = hit.SelectedItem;
                matched++;
            }
            return matched;
        }

        // One link of the chain. Returns true when a selection was made.
        bool TryAdvance(ApplyContext context, Pending pick) {
            var state = context.State;
            var open = state.Selections.Where(s => !s.Selected).ToList();
            string wanted = pick.Chain[pick.Position];
            string label = pick.Entry.Label;

            List<FeatureSelectionState> targets;
            bool rerouting = false;
            if (pick.Position > 0) {
                // The child selection of a picked item is the open selection whose Selection is that feature.
                targets = open.Where(s => ReferenceEquals(s.Selection, pick.Parent.Feature)).ToList();
                if (targets.Count == 0) {
                    pick.Failure = StepResult.Open(label, OpenReason.SelectionMissing, Messages.Get("step.no_further", pick.Chain[pick.Position - 1]));
                    return false;
                }
            } else if (pick.Entry.In != null) {
                var outcome = NameMatcher.Match(pick.Entry.In, open.Select(GameNames.OfSelection).ToList());
                if (outcome.Kind == MatchKind.None) {
                    pick.Failure = StepResult.Open(label, OpenReason.SelectionMissing, null, outcome.Suggestions);
                    // Not part of this level at all (not merely filled already): in the fallback phase the name is
                    // looked up on the open pages as for a bare name. If nothing fits, "no such selection" stays.
                    if (!fallback || AnySelected(context, pick.Entry.In)) return false;
                    rerouting = true;
                }
                // Several open slots of the same selection (two "Feat" slots) are tried in order.
                // Different selections sharing the name are an ambiguity, not something to guess.
                targets = rerouting ? open
                    : outcome.Kind == MatchKind.Unique
                    ? new List<FeatureSelectionState> { (FeatureSelectionState)outcome.Match.Tag }
                    : outcome.Tied.Select(t => (FeatureSelectionState)t.Tag).ToList();
                if (!rerouting && targets.Select(t => t.Selection).Distinct().Count() > 1) {
                    pick.Failure = StepResult.Open(label, OpenReason.Ambiguous,
                        string.Join(", ", targets.Select(t => (t.Selection as Kingmaker.Blueprints.SimpleBlueprint)?.name ?? "?").Distinct()));
                    return false;
                }
            } else {
                targets = open;
            }

            // Resolve the name in every target; keep unique hits.
            var hits = new List<KeyValuePair<FeatureSelectionState, IFeatureSelectionItem>>();
            MatchOutcome lastOutcome = null;
            foreach (var selection in targets) {
                var outcome = NameMatcher.Match(wanted, Items(context, selection).Select(GameNames.OfItem).ToList());
                lastOutcome = Prefer(lastOutcome, outcome);
                if (outcome.Kind == MatchKind.Unique)
                    hits.Add(new KeyValuePair<FeatureSelectionState, IFeatureSelectionItem>(selection, (IFeatureSelectionItem)outcome.Match.Tag));
            }

            if (hits.Count == 0 && rerouting) return false;   // keeps "no such selection" with its hint
            if (hits.Count == 0) {
                // "Weapon Focus (Greatsword)" written as one name: retry as a chain.
                if (pick.Chain.Count == 1 && NameMatcher.TrySplitParenChain(wanted, out string head, out string tail)) {
                    pick.Chain = new List<string> { head, tail };
                    return TryAdvance(context, pick);
                }
                if (lastOutcome != null && lastOutcome.Kind == MatchKind.Ambiguous)
                    pick.Failure = StepResult.Open(label, OpenReason.Ambiguous, string.Join(", ", lastOutcome.Tied.Select(t => t.Display)));
                else if (targets.Count > 0)
                    pick.Failure = StepResult.Open(label, OpenReason.NotFound, null, lastOutcome?.Suggestions);
                else if (pick.Failure == null)
                    // Nothing open at all. Keep a more specific reason from an earlier pass if there is one.
                    pick.Failure = StepResult.Open(label, OpenReason.SelectionMissing);
                return false;
            }

            // A bare name must not be guessed across different selections.
            if (pick.Position == 0 && (pick.Entry.In == null || rerouting)) {
                var blueprints = hits.Select(h => h.Key.Selection).Distinct().ToList();
                if (blueprints.Count > 1) {
                    if (rerouting) return false;   // several pages offer it: keep "no such selection" and its hint
                    pick.Failure = StepResult.Open(label, OpenReason.Ambiguous,
                        string.Join(", ", hits.Select(h => GameNames.OfSelection(h.Key).Display).Distinct()));
                    return false;
                }
            }

            foreach (var hit in hits) {
                var unit = context.Controller.GetUnit(hit.Key.Selection).Descriptor;
                if (!hit.Key.Selection.CanSelect(unit, state, hit.Key, hit.Value)) {
                    pick.Failure = StepResult.Open(label, OpenReason.NotSelectable, Unmet(hit.Key, hit.Value, context));
                    continue;
                }
                if (!context.Controller.SelectFeature(hit.Key, hit.Value)) {
                    pick.Failure = StepResult.Open(label, OpenReason.NotSelectable);
                    continue;
                }
                pick.Parent = hit.Value;
                pick.Failure = null;
                if (rerouting) pick.RoutedTo = GameNames.OfSelection(hit.Key).Display;
                pick.Position++;
                pick.Done = pick.Position >= pick.Chain.Count;
                return true;
            }
            return false;
        }

        // What is selected right now, as "selection=item" blueprint names.
        static List<string> SelectedNow(ApplyContext context) =>
            context.State.Selections.Where(s => s.Selected && s.SelectedItem?.Feature != null)
                .Select(s => $"{(s.Selection as Kingmaker.Blueprints.SimpleBlueprint)?.name}={s.SelectedItem.Feature.name}").ToList();

        // Whether a page of that name is part of this level and already filled.
        static bool AnySelected(ApplyContext context, string scope) =>
            NameMatcher.Match(scope, context.State.Selections.Where(s => s.Selected).Select(GameNames.OfSelection).ToList()).Kind != MatchKind.None;

        // An ambiguity is more useful to report than "not found"; a unique hit beats both.
        static MatchOutcome Prefer(MatchOutcome current, MatchOutcome next) {
            if (current == null) return next;
            if (next.Kind == MatchKind.Ambiguous && current.Kind == MatchKind.None) return next;
            if (next.Kind == MatchKind.None && current.Kind == MatchKind.None && next.Suggestions.Count > current.Suggestions.Count) return next;
            return current;
        }

        // Same enumeration the UI uses for a selection page.
        static IEnumerable<IFeatureSelectionItem> Items(ApplyContext context, FeatureSelectionState selection) =>
            selection.Selection.ExtractSelectionItems(context.Controller.Unit.Descriptor, context.Controller.Preview.Descriptor);

        // The game's own wording for prerequisites that are not met.
        static string Unmet(FeatureSelectionState selection, IFeatureSelectionItem item, ApplyContext context) {
            if (item.Feature == null) return null;
            var unit = context.Controller.GetUnit(selection.Selection).Descriptor;
            var texts = new List<string>();
            foreach (var prerequisite in item.Feature.GetComponents<Prerequisite>()) {
                if (prerequisite.Check(selection, unit, context.State)) continue;
                string text = prerequisite.GetUIText(unit);
                if (!string.IsNullOrEmpty(text)) texts.Add(text);
            }
            return texts.Count > 0 ? string.Join("; ", texts) : null;
        }
    }
}
