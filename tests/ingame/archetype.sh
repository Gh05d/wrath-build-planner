#!/usr/bin/env bash
# A pick on a page that only the archetype adds must survive the window's own refresh (issue #2): the class page
# used to take over the archetype a frame after Apply by removing and re-adding it, which dropped the pick.
# Usage: archetype.sh creation|levelup — from the main menu (dev-bridge/launch.sh). Does not touch existing saves.
source "$(dirname "$0")/lib.sh"
push_builds

if [ "${1:-creation}" = creation ]; then
  bridge 'clicktext New game' 'wait 3' 'clicktext Main Story' 'wait 1' 'clicktext Next' 'wait 3' 'clicktext Next' 'wait 8' >/dev/null
  build=scaled-fist.json
else
  load_fixture || exit 1
  open_levelup 2000
  build=scaled-fist-levelup.json
fi
bridge "invoke WrathBuildPlanner.Engine.TestHooks.Assign $build" >/dev/null
first=$(press_apply)
expect "$first" 'Archetype: Scaled Fist' 'archetype applied'
expect "$first" 'Scaled Fist Bonus Feat: Crane Style — applied' 'archetype page pick applied'
expect "$first" ' 0 open' 'nothing left open'

# The window refreshes on LateUpdate; only what is still set some frames later counts.
bridge 'wait 3' "shot archetype-${1:-creation}" >/dev/null
second=$(press_apply)
expect "$second" 'Scaled Fist Bonus Feat: Crane Style — already set' 'archetype page pick survived the refresh'
expect "$second" '0 applied' 'second apply changes nothing'
exit $FAILED
