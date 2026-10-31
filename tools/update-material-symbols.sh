#!/bin/sh
# Regenerates the Material Symbols Rounded subsets in src/ServerDesk.App/Assets/Fonts.
# Static instances (opsz 20, wght 400, GRAD 0) with only the icons below; FILL 0 and FILL 1.
# Add an icon name to ICONS (keep it in sync with the app) and run this script.
set -eu
ICONS="add arrow_back arrow_downward arrow_forward arrow_upward bolt bookmark_add check_circle chevron_left chevron_right close content_copy
create_new_folder dark_mode data_object database delete deployed_code desktop_windows dns draft drive_file_move edit error expand_more file_copy folder
folder_open history info key keyboard_command_key laptop_mac left_panel_close left_panel_open light_mode lock lock_open
monitor_heart more_horiz play_arrow refresh search settings shield space_dashboard splitscreen_right star table terminal visibility
visibility_off warning"
OUT="$(dirname "$0")/../src/ServerDesk.App/Assets/Fonts"
NAMES=$(printf '%s\n' $ICONS | sort | paste -sd, -)
for pair in "0 Outline" "1 Filled"; do
  set -- $pair
  CSS=$(curl -fsS -A "curl/8" "https://fonts.googleapis.com/css2?family=Material+Symbols+Rounded:opsz,wght,FILL,GRAD@20,400,$1,0&icon_names=$NAMES&display=block")
  URL=$(printf '%s' "$CSS" | grep -oE "url\([^)]+\)" | head -1 | sed 's/^url(//;s/)$//')
  curl -fsS "$URL" -o "$OUT/MaterialSymbolsRounded-$2.ttf"
done
echo "Updated $(printf '%s\n' $ICONS | wc -l | tr -d ' ') icons in $OUT"
