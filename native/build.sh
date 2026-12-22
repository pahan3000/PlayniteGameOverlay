#!/bin/sh
# Needs mingw-w64 (Ubuntu: gcc-mingw-w64-x86-64-win32 gcc-mingw-w64-i686-win32).
# Output goes to ../PadGate/x64|x86/. padgate.dll is the generic build; padgate_1_3 / _1_4 / _9_1_0 export the same ordinal numbers as the
# real xinput1_3.dll / xinput1_4.dll / xinput9_1_0.dll, so a game that imports XInput by ordinal also works. PadGate.cs copies the matching one.
set -e
cd "$(dirname "$0")"
F="-O2 -s -shared -static-libgcc -Wall -Wl,--kill-at -Wl,--enable-stdcall-fixup"
mkdir -p ../PadGate/x64 ../PadGate/x86
for V in "" 1_3 1_4 9_1_0; do
  if [ -z "$V" ]; then DEF=padgate_xinput.def; OUT=padgate.dll; else DEF=padgate_xinput$V.def; OUT=padgate_$V.dll; fi
  x86_64-w64-mingw32-gcc-win32 $F padgate_xinput.c $DEF -o ../PadGate/x64/$OUT -lpsapi
  i686-w64-mingw32-gcc-win32   $F padgate_xinput.c $DEF -o ../PadGate/x86/$OUT -lpsapi
done
