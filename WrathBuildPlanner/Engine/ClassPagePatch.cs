using HarmonyLib;
using Kingmaker.Blueprints.Classes;
using Kingmaker.UI.MVVM._VM.CharGen.Phases.Class;

namespace WrathBuildPlanner.Engine {
    /// <summary>
    /// The class page takes over the archetype from the level-up controller on LateUpdate (and again whenever the
    /// window rebuilds its pages, e.g. after leaving a premade character). It does so by removing and re-adding the
    /// archetype even when that very archetype is already set. For the moment in between, the pages only the
    /// archetype adds do not exist, and the game silently drops the picks on them (issue #2: Scaled Fist Bonus
    /// Feat). Setting what is already set is skipped; the page's own text still updates.
    /// </summary>
    [HarmonyPatch(typeof(CharGenClassPhaseVM), "OnSelectorArchetypeChanged")]
    static class ClassPagePatch {
        static bool Prefix(CharGenClassPhaseVM __instance, BlueprintArchetype __0) {
            if (__0 == null) return true;
            var controller = __instance.m_LevelUpController;
            var cls = controller?.State?.SelectedClass;
            if (cls == null) return true;
            var archetypes = controller.Preview?.Progression.GetClassData(cls)?.Archetypes;
            if (archetypes == null || archetypes.Count != 1 || archetypes[0] != __0) return true;

            Logging.Log.Engine.Debug($"class page: archetype {__0.name} is already set, not re-added");
            __instance.UpdateTooltipTemplate(false);
            __instance.UpdateClassInformation();
            return false;
        }
    }
}
