# C3 source code

An unofficial reimplementation of Cossacks 3 in Unity: an authoritative
server simulation in DOTS with a Unity presentation on top. It plays
single-player matches and LAN matches, with saves, replays, a map editor,
generated maps and bots scripted in Luau.

This repository is the published source of the game, one commit per
release. It is provided as-is.

## What you need

- Your own copy of Cossacks 3. No game data ships here: the game reads its
  art, terrain, sound and gameplay data from your install at run time.
- The Unity editor version in `ProjectSettings/ProjectVersion.txt`.
- A C++ toolchain for the native libraries, and the third-party
  libraries BUILD.md lists, from nuget.org.
- The .NET 10 SDK for the launcher, which finds a Steam or GOG install
  and starts the game.

How to build and run it is in [BUILD.md](BUILD.md).

## What is left out

The release builds carry a few parts this source does not:

- opening the original game's `.map` files (generated maps, saves and
  replays remain);
- the fleet and Maratha addons;
- the tests and the internal development tooling.

## Licence

GNU General Public License version 3 or later ([LICENSE](LICENSE)), with
an additional permission to combine the program with the Unity engine and
Unity's packages ([LICENSE-EXCEPTION](LICENSE-EXCEPTION)). Third-party
components keep their own licences, listed in [NOTICE](NOTICE).

## Contributing

Outside contributions are welcome as issues and pull requests. A
contribution can only be merged after its author signs a contributor
licence agreement.

## Disclaimer

C3 is not affiliated with, endorsed by or connected to GSC Game
World. Cossacks is a trademark of its owner.
