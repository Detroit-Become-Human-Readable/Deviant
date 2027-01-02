# Detached Detroit SDK diagnostic

The optional Lua script in this folder observes the menu's lifecycle and camera identity; it does not create, move, or remove game objects, read player data, or modify retail archives. It deliberately does not query camera position/FOV until the menu-specific identity and camera call contracts are verified. It caps observation at 12 samples and 16 lifecycle events, with at least 500 ms between samples, and clears its stability state on transitions. This is a diagnostic, not part of the normal Deviant build.

Pinned upstream: [DetroitSDK a206b9d](https://github.com/BZIUKK/DetroitSDK/tree/a206b9d6d8d5bfb03be98c909c301e26137386b5), MIT. The small `portability.patch` fixes MSVC DLL export declaration consistency, a missing standard header, and locates configuration beside the loader module rather than the game. Upstream license is included; MinHook and Lua notices remain with the upstream source. No upstream binary, game asset, or stock archive is distributed here. The pinned source ZIP SHA-256 is `2e72f7820425c8103a490f719a0cb23ff392932b885bf522efce8f9fd21c685a`.

Offline testing: compile Lua 5.1 from the pinned vendored source (or use an existing local Lua 5.1 interpreter). Run `lua test.lua menu_identity.lua`. It uses an entirely synthetic SDK surface and must not be run as a game mod. Then build the SDK's `dbh_tests` target and run it before building a candidate DLL. The two portability fixes and detached config change passed all 872 upstream unit checks in MSVC Release; the GNU-only task, registrar and audio thunks are absent on MSVC. Passing these tests is not runtime validation.

For a separately reviewed, opt-in runtime test, use a detached DLL directory containing only `mods/menu_identity.lua`, and configure the SDK's optional audio, navigation, sequence and UI alteration hooks off. Keep the game and its assets untouched. Establish a visibly stable stock menu before attempting the diagnostic; a missing log or early process exit is a failed test, not evidence of a working loader. Do not automatically retry after startup faults. No spawn/export path is claimed.

## Second-stage object identity

Do not include menu_objects.lua in the first bootstrap candidate. This
optional second-stage diagnostic can be reviewed only after the stock
menu and the SDK camera/lifecycle baseline have been observed reliably.
It resolves only the two authored MENU and Chloe holder names proven in
the native index and shipped script references. The registration and
activation method call forms are independently observed in shipped Lua
(collections 329361 and 81503 respectively). It checks registration
before activation, rejects unqualified/missing userdata, re-resolves
holders on each sample, stops on a malformed result or error, and never
writes or retains a handle. Four samples, 500ms apart, after an exact
stable active menu generation; no script invocation while booting.
Run the synthetic host test as lua test_menu_objects.lua menu_objects.lua.
This is not a runtime success receipt.
