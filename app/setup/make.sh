#!/bin/sh
set -e
cd "$(dirname "$0")"
x86_64-w64-mingw32-windres setup.rc -O coff -o setup.res
x86_64-w64-mingw32-gcc -municode -mwindows -Os -s -static setup.c setup.res -o ../../Setup.exe
rm setup.res
