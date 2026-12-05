"""Apply a NAOTomy JSON dump (naotomy <image> --json dump.json) to the open IDA database.

File > Script file... and pick the dump. Names methods, MethodTables, statics, string literals and interface
dispatch cells, declares the types' memory layouts and sets method prototypes (best effort).
"""
import json

import ida_bytes
import ida_typeinf
import idc
import ida_funcs
import ida_kernwin
import ida_nalt
import ida_name

# Invalid characters become '_'; a name already in use gets a numeric suffix.
NAME_FLAGS = ida_name.SN_NOCHECK | ida_name.SN_FORCE | ida_name.SN_NOWARN


def apply(dump):
    base = ida_nalt.get_imagebase()
    if dump.get("declarations"):
        errors = ida_typeinf.idc_parse_types(dump["declarations"], 0)
        if errors:
            print("NAOTomy: IDA could not parse %d declarations" % errors)

    for s in dump["symbols"]:
        ea = base + s["rva"]
        if s["kind"] == "function":
            ida_funcs.add_func(ea)
        ida_name.set_name(ea, s["name"], NAME_FLAGS)
        func = ida_funcs.get_func(ea)
        if func and func.start_ea == ea:
            ida_funcs.set_func_cmt(func, s["comment"], True)
        else:
            ida_bytes.set_cmt(ea, s["comment"], True)
        if s.get("type"):
            idc.SetType(ea, s["type"])
    print("NAOTomy: applied %d symbols" % len(dump["symbols"]))


path = ida_kernwin.ask_file(0, "*.json", "NAOTomy JSON dump")
if path:
    with open(path, encoding="utf-8") as f:
        apply(json.load(f))
