"""Writes server/Services/name-forms.txt: how the server recognises the same map name in another writing (see MapName.cs).

Only needed again for a new version of Unicode. Usage: python tools/make-name-forms.py
Each line has hexadecimal UTF-16 units: a character and what it is made of (NFKD), or * with a combining class and its characters.
Korean syllables are left out, because the server calculates those. So is everything above FFFF: names can't have it.
"""
import pathlib
import unicodedata

chars = [chr(c) for c in range(0x10000) if not 0xD800 <= c < 0xE000 and not 0xAC00 <= c < 0xD7A4]


def units(text):
    data = text.encode("utf-16-be")
    return " ".join(f"{data[i] << 8 | data[i + 1]:X}" for i in range(0, len(data), 2))


lines = [f"# Unicode {unicodedata.unidata_version}, made by tools/make-name-forms.py"]
lines += [f"{units(c)} {units(made)}" for c in chars if (made := unicodedata.normalize("NFKD", c)) != c]
classes = {}
for c in chars:
    if unicodedata.combining(c):
        classes.setdefault(unicodedata.combining(c), []).append(c)
lines += [f"*{number:X} {units(''.join(marks))}" for number, marks in sorted(classes.items())]
target = pathlib.Path(__file__).parent.parent / "server" / "Services" / "name-forms.txt"
target.write_text("\n".join(lines) + "\n", encoding="ascii", newline="\n")
