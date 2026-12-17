RARA Desk Pen v1.0.9

Pens for notes and doodles in the air of a VRChat world.
Drop a prefab into the scene and it works. No room, no manager prefab, no setup step.
Everyone in the instance sees the lines, late joiners included.
Lines are 3 mm wide by default (4 mm with the larger _x2 versions), fine enough for writing and line drawings.
Each player can change the colour, the width and the glow on a small palette at hand.


== Requirements

- Unity 2022.3 (a VRChat world project; tested with 2022.3.22f1)
- VRChat SDK - Worlds (tested with 3.10.6; UdonSharp comes with the SDK)
- Tested in PC worlds
  The shaders also build for Quest, Android and iOS and there are phone controls, but it is not yet tested on those devices


== Install

Install it either with the VCC (or ALCOM) or from the unitypackage, not both.

With the VCC / ALCOM (recommended; updates are easy)
1. In the VCC (or ALCOM) settings, under packages, add this repository:
   https://rara-vrc.github.io/rara-desk-pen/index.json
2. In the project's manage page add "RARA Desk Pen" (VRChat SDK - Worlds comes with it).
3. It shows in the Project window under Packages > RARA Desk Pen.
   If you had installed the unitypackage before, the old Assets/RARA/DeskPen is removed and replaced;
   pens already placed in your scenes keep working.

From the unitypackage
1. Add VRChat SDK - Worlds to the project with the VCC (or ALCOM).
2. Import the unitypackage (it goes to Assets/RARA/DeskPen).


== Placing

Drag a prefab from the Prefabs folder onto a desk or table in your scene.

- DeskPen_Set2   2 pens (white, red)
- DeskPen_Set4   4 pens (white, red, green, blue)
- DeskPen_Set8   8 pens (black, red, blue, green, yellow, orange, purple, white)
- DeskPen_Set2_x2, DeskPen_Set4_x2, DeskPen_Set8_x2   larger versions of each (about 1.4 times)

With the regular prefabs the 4-pen stand is about 20 cm wide and a pen about 20 cm long.
With the _x2 versions the 4-pen stand is about 28 cm wide and a pen about 29 cm long.
The default line width is 3 mm for the regular prefabs and 4 mm for the _x2 versions.

Put the bottom of the stand on the table surface.
The side you see from the Scene view when you drop it is the front; the buttons are at the right end.
Any number of sets can be in one scene; each works on its own.
Turning a set is fine. Keep its scale at 1; for bigger pens use the _x2 versions.


== Using the pens

- Hold a pen and keep the trigger pressed to draw.
  On desktop, hold a pen and keep the left mouse button pressed.
- Press the trigger twice quickly for the eraser (a faint ball shows at the tip).
  Keep the second press held to erase at once. Any line the ball touches is erased, whoever drew it.
  Press twice again, or let go of the pen, to get the pen back.
- On desktop, with a pen in hand:
  Backspace       undo your newest line
  hold Tab        draw with the mouse on a sheet in front of your eyes
  scroll wheel    turn the pen (also trackpad scrolling; no Alt needed; it straightens again when you let go)
- A pen you let go of floats where you left it.
  It flies back to its stand when it is far from the stand or stuck in a wall or the floor.
- On phones (Android, iOS), hold a pen and keep the Use button pressed to draw.
  There is no Backspace, Tab or scroll there; tap the stand's erase button to undo your newest line.
- The drawer sees the line while drawing; everyone else sees it when the trigger is released.


== Colour, width and glow palette

With a pen in hand you can open a palette for the colour, the width and the glow.
- VR: bring your other hand to the pen tip. The palette opens above that hand.
  Touch it with the pen tip to pick. Move the hand away from the pen to close it.
- Desktop: hold a pen and press Q. The palette opens in front of your eyes.
  Aim with the centre of the screen and left-click to pick. Press Q again, or let go of the pen, to close it.
  A click on the palette picks; a click anywhere else draws, with the palette still open.
  While drawing with Tab, put the pen tip over the palette and click to pick.
- Phones: while you hold a pen, a small colour circle shows on the left of the screen. Tap it and the palette
  opens in front of you. Aim with the centre of the screen and press Use to pick. Tap the circle again, or let go
  of the pen, to close it.
- On the palette:
  colour disc        hue and saturation
  upright bar        brightness
  drop-shaped bar    line width (1 mm to 12 mm)
  glowing bar        how much the lines glow (bottom = no glow, higher = stronger)
  dots at the bottom the pen's own colour (left end) and eight quick colours
  dot at top right   the current colour
- The colour belongs to the pen. Its band changes too, and everyone sees it.
  A pen sent back with the return button gets its own colour back.
- The width and the glow are each player's own settings; they do not change anyone else's.
  A line keeps the width and glow it was drawn with, and everyone sees it the same way.
- A glowing line gets brighter, and in a world with bloom (post-processing) its light spreads.
- The lines glow a little from the start (Line Glow on the stand changes it).
- The coloured band at the back of a pen shows the pen's current colour and glows with your glow setting.
  Without bloom (and on Quest) it only gets brighter.
- The first time you take up a pen, a short hint says how to open the palette.
- Only you see your palette.


== Buttons

- Front button (round arrow): erase
  tap                       undo your newest line
  hold (about 0.3 s)        erase all of your own lines
  keep holding for 2 s      erase every line of this set, for everyone
  Each stage gives a small buzz in the hand and a click.
- Back button (down arrow): return pens
  Sends every pen nobody holds back to the stand.

The buttons and the eraser act only on lines drawn with the pens of their own stand.


== Settings

On the prefab's root (DeskPen_SetN), component DeskPenSet:
- Line Width     width of the lines (m). 0.003 = 3 mm (the _x2 versions: 0.004 = 4 mm).
- Max Distance   a let-go pen farther than this from its stand flies home (m).
- Line Glow      default glow of the lines (0 none, 1 full; default 0.3, a little glow) until a player changes it on the palette.
- Player Settings   off: no palette (fixed colours, width and glow).
- Max Points     how much line all pens of the stand can hold together (points). Default 0 = no limit.
                 Set a number only to guard memory: one point uses about 0.4 KB; 100000 is about 800 m of straight line.

On each pen (under Pens), component DeskPen:
- Ink Color      colour of the pen's lines. The colour band of the pen is the material DP_Band_<colour>.
- Min Spacing / Max Spacing / Turn Angle   spacing of the line points, tuned for fine line drawing.
- Eraser Radius  size of the eraser (m).

The stand and line materials are in the Materials folder.
On the line material DP_Line, Glow at Full sets how bright a fully glowing line gets (default 4).


== Good to know

- Lines can be drawn up to about 16 m from the stand; farther points stop at that edge.
- Lines never disappear by themselves; they stay until someone erases them.
- There is no limit on how much can be drawn. More lines use more memory on every player's machine
  (about 0.4 KB per point). With a Max Points limit set, the stand stops drawing past it and a card says so;
  erase some lines to draw again.
- Every player keeps the lines on their own machine. Players who join later get them from someone
  already there, a little at a time; after a lot of drawing it takes a while (about 8 s per 10000 points).
  Received lines are added about one line per frame, so joining does not cause a hitch.
- Lines stay after the drawer leaves the world.
- Quest and phones have little memory: in a world where a lot may be drawn, a Max Points limit is a good idea
  (100000 points is about 40 MB).
- The stand is meant to stay put in the world (the pens can be carried anywhere).
- No realtime lights. The stand and pens use the Standard shader.
- Lines are drawn as round tubes of the drawn shape, the same width from every side.
  Far lines keep a minimum width on screen instead of breaking up.


== Files

- Prefabs     the three prefabs
- Scripts     UdonSharp scripts
- Shaders     the line shader (RARA/DeskPen/Line) and the palette shader (RARA/DeskPen/Palette)
- Models, Materials, Textures, Audio   looks and sounds
- Editor/DeskPenBuilder   rebuilds the prefabs (menu Tools > RARA > Desk Pen > Build Prefabs). (unitypackage version only)
  Rebuilding drops your changes to the prefabs. You do not need it normally.
- Docs        this file, credits, licence (MIT: LICENSE.txt, summary Terms_en.txt)


== Troubleshooting

- No line appears
  Check that you hold the pen and keep the trigger pressed. ClientSim works for testing.
- A pen keeps flying back to the stand
  Check that the place you let it go is not inside a collider of a wall, floor or table (layers Default and Environment).


RARA
