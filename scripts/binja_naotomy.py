"""Apply a NAOTomy JSON dump (naotomy <image> --json dump.json) to the open Binary Ninja view.

Run it from the scripting console (it uses `bv`). Names methods, MethodTables, statics, string literals and interface
dispatch cells, declares the types' memory layouts and sets method prototypes (best effort).
"""
import io
import json

from binaryninja import Symbol, SymbolType, interaction

path = interaction.get_open_filename_input("NAOTomy JSON dump", "*.json")
if path:
    with io.open(path, encoding="utf-8") as f:
        dump = json.load(f)
    if dump.get("declarations"):
        for name, t in bv.parse_types_from_string(dump["declarations"]).types.items():
            bv.define_user_type(name, t)

    for s in dump["symbols"]:
        addr = bv.start + s["rva"]  # a PE view starts at the image base
        if s["kind"] == "function":
            bv.create_user_function(addr)
            bv.define_user_symbol(Symbol(SymbolType.FunctionSymbol, addr, s["name"]))
        else:
            bv.define_user_symbol(Symbol(SymbolType.DataSymbol, addr, s["name"]))
        bv.set_comment_at(addr, s["comment"])
        if s.get("type") and bv.get_function_at(addr):
            try:
                bv.get_function_at(addr).type = bv.parse_type_string(s["type"])[0]
            except SyntaxError:
                pass
    print("NAOTomy: applied %d symbols" % len(dump["symbols"]))
