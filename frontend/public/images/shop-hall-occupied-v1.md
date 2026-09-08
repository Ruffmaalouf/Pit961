# Occupied lift artwork

Generated with the built-in image-generation skill on 2026-09-08, editing the existing `shop-hall-v1.png`. Project output: `shop-hall-occupied-v1.png`. Original generation retained outside the project. Two rejected cutouts with opaque checkerboard backgrounds were removed from the project; their original generated files remain available.

## Final prompt

Edit this exact image in place. Preserve exact camera, crop, dimensions, perspective, walls, tool cabinets, roof, lighting, floor and lift post locations. Change ONLY the three lift positions: place one realistic charcoal Jeep Wrangler SUV on left lift, one realistic silver sedan on middle lift, one realistic blue sedan on right lift. All THREE vehicles must be RAISED high on the lifts with wheels clearly suspended at least a meter above floor, supported at chassis by clearly visible raised yellow steel lifting arms connected to the existing black vertical posts. No lift arms remaining at floor level except permanent post base plates. Wheels hanging free, realistic contact chassis to raised arms. Vehicle noses pointing toward front/right of image, bodies fit between each pair of posts without crossing into neighboring lift. Left vehicle and raised mechanism entirely within left 39 percent image, middle entirely within x39-69 percent, right entirely within x69-100 percent. Do not move any posts or change architecture. No added text, no graphics, no interface. Exact same realistic architectural rendering, purple edge lights and cyan floor outlines. This image will be layered over its original empty version so background alignment must remain exact.

## Implementation and inspection

The rendered occupied scene is composited in three independently clipped regions over the empty/lowered version. An open job enables only its region, showing both a car and raised support arms; removing the job restores the empty/lowered artwork. This is a fixed-view state illustration, not a continuous hydraulic animation, live telemetry or a model-specific vehicle renderer. The three example body styles are illustrative and do not assert exact customer vehicle appearance. The same un-cropped 16:9 framing is preserved across sizes so the layers align. On small screens the job labels move below the scene, while the cars remain visible.

An explicitly labelled occupied-lift preview is available only when the live board is empty. It creates no business records or links. The live Jeep job was inspected with only its left-hand lift raised; the remaining two positions stayed empty/lowered.
