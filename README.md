# ParksMovie source

`ParksMovie.cs` is the complete C# source for the companion DLL in this package. It uses Cities: Skylines II and Unity assemblies from the installed game. Those assemblies are supplied by the game.

The mod looks for a local `Movie.mp4` override in the game's `Mods/ParksMovie` folder and otherwise uses the bundled clip or built-in animation. It reads scene objects to locate the screens and speakers, then samples frames of the playing clip to tint the projection beam. The mod source contains no network client or analytics. Its own playback messages omit absolute file paths. The game engine and video decoder can emit their own diagnostics.
