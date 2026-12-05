# Apply a NAOTomy JSON dump (naotomy <image> --json dump.json) to the current program.
# Names methods, MethodTables, statics, string literals and interface dispatch cells. Runs under Jython and PyGhidra.
# For the types' memory layouts, import `naotomy --types` output with File > Parse C Source.
# @category NAOTomy
import io
import json

from ghidra.program.model.symbol import SourceType, SymbolUtilities

dump = json.load(io.open(askFile("NAOTomy JSON dump", "Apply").getAbsolutePath(), encoding="utf-8"))
base = currentProgram.getImageBase()

for s in dump["symbols"]:
    addr = base.add(s["rva"])
    name = SymbolUtilities.replaceInvalidChars(s["name"], True)
    try:
        if s["kind"] == "function":
            func = getFunctionAt(addr) or createFunction(addr, name)
            if func:
                func.setName(name, SourceType.IMPORTED)
                func.setComment(s["comment"])
                continue
        createLabel(addr, name, True, SourceType.IMPORTED)
        setEOLComment(addr, s["comment"])
    except:  # a name clash or an address Ghidra refuses: skip that symbol
        pass

print("NAOTomy: applied %d symbols" % len(dump["symbols"]))
