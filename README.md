# SoniConverter

A tool that converts object/ring data between different Sonic games.

## What's currently done

- Ability to drag-and-drop object/ring files and convert both ways between Sonic 1 and Sonic 3K
- Has an option to convert known objects or not between game formats (Sonic 1 -> S3K only)
- When going S1 -> S3K, choose whether ring strings are split into a separate ring file or kept in the object layout
- When going S3K -> S1, loose rings are packed back into Sonic 1's ring-string objects automatically
- Retains the same filenames in a separate folder to be overwritten to the original files

## What needs to be implemented

- Support for Sonic 2 object/ring formats
- Convert known objects between all games
- Command line support so it can be used when compiling a ROM
- Quiet mode to either show full conversion output or just print out what's been converted or not
- Some form of detection tool that determines which game format the object/ring files are

## Credits
- Techokami - testing it under Linux
- Selbi - general testing and feedback
- MainMemory - [LevelConverter](https://github.com/sonicretro/SonLVL/tree/master/LevelConverter) source code (which helped with the making of this tool) 
