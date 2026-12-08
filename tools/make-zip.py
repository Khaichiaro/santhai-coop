# Builds a release zip with "/" separators (Windows PowerShell 5.1 Compress-Archive writes "\", which some
# extractors turn into files named "BepInEx!core!...").  Usage: python tools/make-zip.py <staging folder> <out.zip>
import os, sys, zipfile
src, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for root, dirs, files in os.walk(src):
        dirs.sort()
        for name in sorted(files):
            full = os.path.join(root, name)
            arc = os.path.relpath(full, src).replace(os.sep, "/")
            z.write(full, arc)
print("wrote", out)
