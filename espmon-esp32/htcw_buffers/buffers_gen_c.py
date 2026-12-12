#!/usr/bin/env python3
"""
htcw_buffers serdes generation script for C
https://github.com/codewitch-honey-crisis/htcw_buffers

buffers_gen_c.py - Parse wire structs from a C header and generate
                   read/write functions for each struct.

Usage: python buffers_gen_c.py [--fixed] [--big-endian] [--lengths] [--prefix <pfx>] [--buffers] [--out <dir>] [--out_h <dir>] <header.h>

Options:
  --fixed           Use fixed-size serialization for strings
                   (transmit entire declared size). Without this flag,
                   strings are length-prefixed on the wire.
  --big-endian     Generate struct read/write functions using big-endian
                   serialization. Without this flag, little-endian is used.
  --lengths        Treat any size_t field that immediately precedes a fixed
                   array as the runtime element count for that array. The
                   count is serialized first (as uint32_t on the wire), then
                   only that many array elements follow. The fixed array's
                   declared length is the maximum capacity. Strings (char[]
                   / wchar_t[]) are unaffected. Mutually exclusive with
                   --fixed.
  --prefix <pfx>   Prepend <pfx> to every generated function name and
                   per-struct #define (not to the MAX_SIZE define).
  --buffers        Also emit buffers.h / buffers.c support files.
  --out <dir>      Directory for generated files (default: same as input).
  --out_h <dir>    Directory for generated header files (default: same as output).

Outputs:
  <stem>_buffers.h   - declarations for all read/write functions
  <stem>_buffers.c   - implementations

Function naming:
  - Typedef names ending in _t have _t stripped
  - struct name precedes _read / _write (no LE/BE suffix)
  - e.g. example_data_message_t -> [prefix]example_data_message_read / [prefix]example_data_message_write
  - The shared buffers.h/.c functions use _le and _be suffixes
"""

"""
MIT License

Copyright (c) 2026 honey the codewitch

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
"""

import os
import re
import sys

from buffers_schema import *          # shared parser + neutral schema model
from buffers_schema import _field_is_string

# ---------------------------------------------------------------------------
# Type mapping
# ---------------------------------------------------------------------------


WIRE_SCALAR_TYPES = {
    'uint8_t', 'uint16_t', 'uint32_t', 'uint64_t',
    'int8_t',  'int16_t',  'int32_t',  'int64_t',
    'float',   'double',
}

# Single-byte wire types have no byte order - no _le/_be suffix needed
SINGLE_BYTE_WIRE_TYPES = {'uint8_t', 'int8_t'}

# C types that map to single-byte wire types (aliases)
SINGLE_BYTE_C_TYPES = {'char', 'unsigned char', 'bool'}








def endian_suffix_for_type(c_type: str, endian_suffix: str) -> str:
    """Return the appropriate endian suffix for a buffers_read/write call.

    Single-byte types (uint8_t, int8_t, char, unsigned char, bool) have no
    byte order, so they use no suffix.  All multi-byte types use the given
    endian_suffix (_le or _be).
    """
    wire = SCALAR_TYPE_MAP.get(c_type, c_type)
    if wire in SINGLE_BYTE_WIRE_TYPES:
        return ""
    return endian_suffix


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------







def type_fn_suffix(type_name: str) -> str:
    """Strip trailing _t from typedef names for use in function names."""
    if type_name.endswith('_t'):
        return type_name[:-2]
    return type_name

def header_stem_to_define_prefix(header_path: str) -> str:
    """Convert header filename stem to a valid uppercase C identifier prefix."""
    stem = os.path.splitext(os.path.basename(header_path))[0]
    ident = re.sub(r'[^A-Za-z0-9]', '_', stem).upper()
    if ident and ident[0].isdigit():
        ident = '_' + ident
    return ident


def struct_size_define_name(struct_name: str, user_prefix: str = "") -> str:
    """Return the #define name for a struct's wire size.

    e.g. nop_message_t  -> NOP_MESSAGE_SIZE
         with user_prefix="EX_" -> EX_NOP_MESSAGE_SIZE
    """
    name = struct_name
    if name.endswith('_t'):
        name = name[:-2]
    name = re.sub(r'[^A-Za-z0-9]', '_', name).upper()
    up = user_prefix.upper()
    return f"{up}{name}_SIZE"

# ---------------------------------------------------------------------------
# Enum parsing
# ---------------------------------------------------------------------------







# ---------------------------------------------------------------------------
# Field parsing
# ---------------------------------------------------------------------------




















# ---------------------------------------------------------------------------
# Top-level struct extraction
# ---------------------------------------------------------------------------






# ---------------------------------------------------------------------------
# Wire size computation
# ---------------------------------------------------------------------------










# ---------------------------------------------------------------------------
# Code generation
# ---------------------------------------------------------------------------


def read_fn_name(user_prefix, struct_name):
    return f"{user_prefix}{type_fn_suffix(struct_name)}_read"


def write_fn_name(user_prefix, struct_name):
    return f"{user_prefix}{type_fn_suffix(struct_name)}_write"


def size_fn_name(user_prefix, struct_name):
    return f"{user_prefix}{type_fn_suffix(struct_name)}_size"


def gen_read_call(prefix, field, accessor, all_struct_names, indent="    ", endian_suffix="_le"):
    wt = field['wire_type']
    if wt in all_struct_names:
        fn = read_fn_name(prefix, wt)
        return [f"{indent}res = {fn}(&{accessor}, on_read, on_read_state);",
                f"{indent}if(res < 0) {{ return res; }}",
                f"{indent}bytes_read += res;"]
    elif field['is_enum']:
        wt = field['type']
        return [f"{indent}res = read_{wt}(&{accessor}, on_read, on_read_state, &bytes_read);",
                f"{indent}if(res < 0) {{ return res; }}"]
    else:
        c_type = field['type']
        sfx = endian_suffix_for_type(c_type, endian_suffix)
        return [f"{indent}res = buffers_read_{c_type}{sfx}(&{accessor}, on_read, on_read_state, &bytes_read);",
                f"{indent}if(res < 0) {{ return res; }}"]


def gen_write_call(prefix, field, accessor, all_struct_names, indent="    ", endian_suffix="_le"):
    wt = field['wire_type']
    if wt in all_struct_names:
        fn = write_fn_name(prefix, wt)
        return [f"{indent}res = {fn}(&{accessor}, on_write, on_write_state);",
                f"{indent}if(res < 0) {{ return res; }}",
                f"{indent}total += res;"]
    elif field['is_enum']:
        wt = field['type']
        return [f"{indent}res = write_{wt}({accessor}, on_write, on_write_state);",
                f"{indent}if(res < 0) {{ return res; }}",
                f"{indent}total += res;"]
    else:
        c_type = field['type']
        sfx = endian_suffix_for_type(c_type, endian_suffix)
        return [f"{indent}res = buffers_write_{c_type}{sfx}({accessor}, on_write, on_write_state);",
                f"{indent}if(res < 0) {{ return res; }}",
                f"{indent}total += res;"]

def union_fn_base(prefix, root_type):
    """Base name for a root-union helper, e.g. example_message_t -> example_message_union."""
    return f"{prefix}{type_fn_suffix(root_type)}_union"


# --- per-field emitters (accessor-parameterized) ---------------------------
# `base` is the accessor prefix for the field's storage: "s->", "u->",
# "s->uname." etc.  `indent` is the leading whitespace for the field's
# top-level statements; inner loops indent one level (4 spaces) deeper.

def emit_field_write(prefix, f, base, all_struct_names, indent, fixed_mode, endian_suffix):
    ind, ind2 = indent, indent + "    "
    name = f['c_name']
    acc = f"{base}{name}"
    lines = []
    if f['array_len'] is not None:
        is_string = _field_is_string(f)
        length_field = f.get('length_field')
        if length_field is not None:
            lf = f"{base}{length_field}"
            lines.append(f"{ind}/* length-paired array: count is {lf} */")
            lines.append(f"{ind}if({lf} > {f['array_len']}) {{ return BUFFERS_ERROR_EOF; }}")
            lines.append(f"{ind}res = buffers_write_size_t{endian_suffix}({lf}, on_write, on_write_state);")
            lines.append(f"{ind}if(res < 0) {{ return res; }}")
            lines.append(f"{ind}total += res;")
            lines.append(f"{ind}for(size_t i = 0; i < {lf}; ++i) {{")
            lines.extend(gen_write_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2, endian_suffix=endian_suffix))
            lines.append(f"{ind}}}")
        elif fixed_mode or not is_string:
            lines.append(f"{ind}for(int i = 0; i < {f['array_len']}; ++i) {{")
            lines.extend(gen_write_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2, endian_suffix=endian_suffix))
            lines.append(f"{ind}}}")
        else:
            lp_type = length_prefix_type(f['array_len'])
            nul = "'\\0'" if f['type'] == 'char' else "L'\\0'"
            lines.append(f"{ind}{{")
            lines.append(f"{ind2}{lp_type} _len_{name} = 0;")
            lines.append(f"{ind2}for(int i = 0; i < {f['array_len']}; ++i) {{")
            lines.append(f"{ind2}    if({acc}[i] == {nul}) break;")
            lines.append(f"{ind2}    _len_{name}++;")
            lines.append(f"{ind2}}}")
            lines.append(f"{ind2}res = buffers_write_{lp_type}{endian_suffix_for_type(lp_type, endian_suffix)}(_len_{name}, on_write, on_write_state);")
            lines.append(f"{ind2}if(res < 0) {{ return res; }}")
            lines.append(f"{ind2}total += res;")
            lines.append(f"{ind2}for(int i = 0; i < (int)_len_{name}; ++i) {{")
            lines.extend(gen_write_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2 + "    ", endian_suffix=endian_suffix))
            lines.append(f"{ind2}}}")
            lines.append(f"{ind}}}")
    else:
        lines.extend(gen_write_call(prefix, f, acc, all_struct_names, indent=ind, endian_suffix=endian_suffix))
    return lines


def emit_field_read(prefix, f, base, all_struct_names, indent, fixed_mode, endian_suffix):
    ind, ind2 = indent, indent + "    "
    name = f['c_name']
    acc = f"{base}{name}"
    lines = []
    if f['array_len'] is not None:
        is_string = _field_is_string(f)
        length_field = f.get('length_field')
        if length_field is not None:
            lf = f"{base}{length_field}"
            lines.append(f"{ind}/* length-paired array: count goes into {lf} */")
            lines.append(f"{ind}res = buffers_read_size_t{endian_suffix}(&{lf}, on_read, on_read_state, &bytes_read);")
            lines.append(f"{ind}if(res < 0) {{ return res; }}")
            lines.append(f"{ind}if({lf} > {f['array_len']}) {{ return BUFFERS_ERROR_EOF; }}")
            lines.append(f"{ind}for(size_t i = 0; i < {lf}; ++i) {{")
            lines.extend(gen_read_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2, endian_suffix=endian_suffix))
            lines.append(f"{ind}}}")
        elif fixed_mode or not is_string:
            lines.append(f"{ind}for(int i = 0; i < {f['array_len']}; ++i) {{")
            lines.extend(gen_read_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2, endian_suffix=endian_suffix))
            lines.append(f"{ind}}}")
        else:
            lp_type = length_prefix_type(f['array_len'])
            null_lit = "L'\\0'" if f['type'] == 'wchar_t' else "'\\0'"
            lines.append(f"{ind}{{")
            lines.append(f"{ind2}{lp_type} _len_{name};")
            lines.append(f"{ind2}res = buffers_read_{lp_type}{endian_suffix_for_type(lp_type, endian_suffix)}(&_len_{name}, on_read, on_read_state, &bytes_read);")
            lines.append(f"{ind2}if(res < 0) {{ return res; }}")
            lines.append(f"{ind2}if(_len_{name} > {f['array_len']}) {{ return BUFFERS_ERROR_EOF; }}")
            lines.append(f"{ind2}for(int i = 0; i < (int)_len_{name}; ++i) {{")
            lines.extend(gen_read_call(prefix, f, f"{acc}[i]", all_struct_names, indent=ind2 + "    ", endian_suffix=endian_suffix))
            lines.append(f"{ind2}}}")
            lines.append(f"{ind2}if(_len_{name} < {f['array_len']}) {{")
            lines.append(f"{ind2}    {acc}[_len_{name}] = {null_lit};")
            lines.append(f"{ind2}}}")
            lines.append(f"{ind}}}")
    else:
        lines.extend(gen_read_call(prefix, f, acc, all_struct_names, indent=ind, endian_suffix=endian_suffix))
    return lines


def emit_field_size(prefix, f, base, all_struct_names, indent):
    ind, ind2 = indent, indent + "    "
    name = f['c_name']
    acc = f"{base}{name}"
    lines = []
    if f['array_len'] is not None:
        is_string = _field_is_string(f)
        wt = f['wire_type']
        length_field = f.get('length_field')
        if length_field is not None:
            lf = f"{base}{length_field}"
            if wt in all_struct_names:
                nested = size_fn_name(prefix, wt)
                lines.append(f"{ind}{{")
                lines.append(f"{ind2}size += 4; /* size_t count for {name} */")
                lines.append(f"{ind2}for(size_t i = 0; i < {lf}; ++i) {{")
                lines.append(f"{ind2}    size += {nested}(&{acc}[i]);")
                lines.append(f"{ind2}}}")
                lines.append(f"{ind}}}")
            else:
                elem_sz = WIRE_TYPE_SIZES.get(wt, 0)
                lines.append(f"{ind}size += 4 + (size_t){lf} * {elem_sz}; /* count + elements for {name} */")
        elif not is_string:
            if wt in all_struct_names:
                nested = size_fn_name(prefix, wt)
                lines.append(f"{ind}{{")
                lines.append(f"{ind2}for(int i = 0; i < {f['array_len']}; ++i) {{")
                lines.append(f"{ind2}    size += {nested}(&{acc}[i]);")
                lines.append(f"{ind2}}}")
                lines.append(f"{ind}}}")
            else:
                elem_sz = WIRE_TYPE_SIZES.get(wt, 0)
                lines.append(f"{ind}size += (size_t){f['array_len']} * {elem_sz};")
        else:
            lp_type = length_prefix_type(f['array_len'])
            lp_sz = WIRE_TYPE_SIZES[lp_type]
            elem_sz = WIRE_TYPE_SIZES.get(wt, 0)
            nul = "'\\0'" if f['type'] == 'char' else "L'\\0'"
            lines.append(f"{ind}{{")
            lines.append(f"{ind2}{lp_type} _len = 0;")
            lines.append(f"{ind2}for(int i = 0; i < {f['array_len']}; ++i) {{")
            lines.append(f"{ind2}    if({acc}[i] == {nul}) break;")
            lines.append(f"{ind2}    _len++;")
            lines.append(f"{ind2}}}")
            lines.append(f"{ind2}size += {lp_sz} + (size_t)_len * {elem_sz};")
            lines.append(f"{ind}}}")
    else:
        wt = f['wire_type']
        if wt in all_struct_names:
            nested = size_fn_name(prefix, wt)
            lines.append(f"{ind}size += {nested}(&{acc});")
        else:
            sz = WIRE_TYPE_SIZES.get(wt, 0)
            lines.append(f"{ind}size += {sz};")
    return lines


# --- union switch emitters --------------------------------------------------

def emit_union_switch(kind, prefix, uf, member_base, disc_expr,
                      all_struct_names, indent, fixed_mode=True, endian_suffix="_le"):
    """Emit a switch over the discriminator that serializes exactly the
    selected member.  `kind` is 'write' | 'read' | 'size'."""
    ind, ind2 = indent, indent + "    "
    lines = [f"{ind}switch({disc_expr}) {{"]
    for case_name, member in zip(uf['disc_cases'], uf['members']):
        lines.append(f"{ind}case {case_name}: {{")
        if kind == 'write':
            lines.extend(emit_field_write(prefix, member, member_base, all_struct_names, ind2, fixed_mode, endian_suffix))
        elif kind == 'read':
            lines.extend(emit_field_read(prefix, member, member_base, all_struct_names, ind2, fixed_mode, endian_suffix))
        else:
            lines.extend(emit_field_size(prefix, member, member_base, all_struct_names, ind2))
        lines.append(f"{ind2}break;")
        lines.append(f"{ind}}}")
    if kind == 'size':
        lines.append(f"{ind}default: break; /* unknown discriminator: contributes nothing */")
    else:
        lines.append(f"{ind}default: return BUFFERS_ERROR_EOF;")
    lines.append(f"{ind}}}")
    return lines


def _union_member_base(uf, owner_base):
    """Accessor prefix for a union's members given the owner's base ('s->')."""
    if uf['anonymous']:
        return owner_base                      # C11 anonymous union: s->member
    return f"{owner_base}{uf['field_name']}."  # named: s->uname.member


def gen_union_write_helper(prefix, root_type, uf, all_struct_names, fixed_mode, endian_suffix):
    fn = f"{union_fn_base(prefix, root_type)}_write"
    disc = uf['disc_enum']
    lines = [f"static int {fn}(const {root_type}* u, {disc} _disc, buffers_write_callback_t on_write, void* on_write_state) {{"]
    lines.append("    int res;")
    lines.append("    int total = 0;")
    lines.extend(emit_union_switch('write', prefix, uf, "u->", "_disc",
                                   all_struct_names, "    ", fixed_mode, endian_suffix))
    lines.append("    return total;")
    lines.append("}")
    return "\n".join(lines)


def gen_union_read_helper(prefix, root_type, uf, all_struct_names, fixed_mode, endian_suffix):
    fn = f"{union_fn_base(prefix, root_type)}_read"
    disc = uf['disc_enum']
    lines = [f"static int {fn}({root_type}* u, {disc} _disc, buffers_read_callback_t on_read, void* on_read_state) {{"]
    lines.append("    int res;")
    lines.append("    int bytes_read = 0;")
    lines.extend(emit_union_switch('read', prefix, uf, "u->", "_disc",
                                   all_struct_names, "    ", fixed_mode, endian_suffix))
    lines.append("    return bytes_read;")
    lines.append("}")
    return "\n".join(lines)


def gen_union_size_helper(prefix, root_type, uf, all_struct_names):
    fn = f"{union_fn_base(prefix, root_type)}_size"
    disc = uf['disc_enum']
    lines = [f"static size_t {fn}(const {root_type}* u, {disc} _disc) {{"]
    body = emit_union_switch('size', prefix, uf, "u->", "_disc",
                             all_struct_names, "    ", True)
    lines.append("    size_t size = 0;")
    # If every member is a fixed-size scalar/array, the switch never touches u.
    if not any("u->" in ln for ln in body):
        lines.append("    (void)u;")
    lines.extend(body)
    lines.append("    return size;")
    lines.append("}")
    return "\n".join(lines)


def gen_enum_write_fn(enum_name, wire_type, endian_suffix="_le"):
    fn = f"write_{enum_name}"
    sfx = endian_suffix_for_type(wire_type, endian_suffix)
    lines = [f"static int {fn}({enum_name} e, buffers_write_callback_t on_write, void* on_write_state) {{"]
    lines.append(f"    {wire_type} tmp = ({wire_type})e;")
    lines.append(f"    return buffers_write_{wire_type}{sfx}(tmp, on_write, on_write_state);")
    lines.append("}")
    return "\n".join(lines)

def gen_write_fn(prefix, struct_name, fields, all_struct_names, fixed_mode=True, endian_suffix="_le"):
    fn = write_fn_name(prefix, struct_name)
    lines = [f"int {fn}(const {struct_name}* s, buffers_write_callback_t on_write, void* on_write_state) {{"]
    if not fields:
        lines.append("    (void)s; (void)on_write; (void)on_write_state;")
        lines.append("    return 0;")
    else:
        lines.append("    int res;")
        lines.append("    int total = 0;")
        for f in fields:
            if f.get('kind') == 'union':
                if f['root_type'] is not None:
                    fn2 = f"{union_fn_base(prefix, f['root_type'])}_write"
                    lines.append(f"    res = {fn2}(&s->{f['field_name']}, s->{f['disc_field']}, on_write, on_write_state);")
                    lines.append("    if(res < 0) { return res; }")
                    lines.append("    total += res;")
                else:
                    member_base = _union_member_base(f, "s->")
                    lines.extend(emit_union_switch('write', prefix, f, member_base,
                                                   f"s->{f['disc_field']}", all_struct_names,
                                                   "    ", fixed_mode, endian_suffix))
            elif f.get('is_length_for') is not None:
                lines.append(f"    /* {f['c_name']}: length for {f['is_length_for']}, written with the array */")
            else:
                lines.extend(emit_field_write(prefix, f, "s->", all_struct_names, "    ", fixed_mode, endian_suffix))
        lines.append("    return total;")
    lines.append("}")
    return "\n".join(lines)


def gen_size_fn(prefix, struct_name, fields, all_struct_names):
    """Generate a function that computes the actual wire size of a struct instance
    (only used in variable-length mode)."""
    fn = size_fn_name(prefix, struct_name)
    lines = [f"size_t {fn}(const {struct_name}* s) {{"]
    if not fields:
        lines.append("    (void)s;")
        lines.append("    return 0;")
        lines.append("}")
        return "\n".join(lines)
    body = []
    for f in fields:
        if f.get('kind') == 'union':
            if f['root_type'] is not None:
                fn2 = f"{union_fn_base(prefix, f['root_type'])}_size"
                body.append(f"    size += {fn2}(&s->{f['field_name']}, s->{f['disc_field']});")
            else:
                member_base = _union_member_base(f, "s->")
                body.extend(emit_union_switch('size', prefix, f, member_base,
                                              f"s->{f['disc_field']}", all_struct_names, "    "))
        elif f.get('is_length_for') is not None:
            # Counted by its paired array's size contribution.
            continue
        else:
            body.extend(emit_field_size(prefix, f, "s->", all_struct_names, "    "))
    lines.append("    size_t size = 0;")
    # A struct made only of fixed-size scalars/arrays computes a constant size
    # without ever touching s; keep the compiler quiet under -Wextra.
    if not any("s->" in ln for ln in body):
        lines.append("    (void)s;")
    lines.extend(body)
    lines.append("    return size;")
    lines.append("}")
    return "\n".join(lines)


def gen_enum_read_fn(enum_name, wire_type, endian_suffix="_le"):
    fn = f"read_{enum_name}"
    sfx = endian_suffix_for_type(wire_type, endian_suffix)
    lines = [f"static int {fn}({enum_name}* e, buffers_read_callback_t on_read, void* on_read_state, int* bytes_read) {{"]
    lines.append(f"    {wire_type} tmp;")
    lines.append(f"    int res = buffers_read_{wire_type}{sfx}(&tmp, on_read, on_read_state, bytes_read);")
    lines.append("    if(res < 0) { return res; }")
    lines.append(f"    *e = ({enum_name})tmp;")
    lines.append("    return 0;")
    lines.append("}")
    return "\n".join(lines)

def gen_read_fn(prefix, struct_name, fields, all_struct_names, fixed_mode=True, endian_suffix="_le"):
    fn = read_fn_name(prefix, struct_name)
    lines = [f"int {fn}({struct_name}* s, buffers_read_callback_t on_read, void* on_read_state) {{"]
    if not fields:
        lines.append("    (void)s; (void)on_read; (void)on_read_state;")
        lines.append("    return 0;")
    else:
        lines.append("    int res;")
        lines.append("    int bytes_read = 0;")
        for f in fields:
            if f.get('kind') == 'union':
                if f['root_type'] is not None:
                    fn2 = f"{union_fn_base(prefix, f['root_type'])}_read"
                    lines.append(f"    res = {fn2}(&s->{f['field_name']}, s->{f['disc_field']}, on_read, on_read_state);")
                    lines.append("    if(res < 0) { return res; }")
                    lines.append("    bytes_read += res;")
                else:
                    member_base = _union_member_base(f, "s->")
                    lines.extend(emit_union_switch('read', prefix, f, member_base,
                                                   f"s->{f['disc_field']}", all_struct_names,
                                                   "    ", fixed_mode, endian_suffix))
            elif f.get('is_length_for') is not None:
                lines.append(f"    /* {f['c_name']}: length for {f['is_length_for']}, read with the array */")
            else:
                lines.extend(emit_field_read(prefix, f, "s->", all_struct_names, "    ", fixed_mode, endian_suffix))
        lines.append("    return bytes_read;")
    lines.append("}")
    return "\n".join(lines)




def generate_h(header_path, user_prefix, structs, fixed_mode=True):
    stem = os.path.splitext(os.path.basename(header_path))[0]
    guard = f"{stem.upper()}_BUFFERS_H"
    define_prefix = header_stem_to_define_prefix(header_path)
    max_size = compute_max_wire_size(structs, fixed_mode=fixed_mode)
    lines = [
        f"#ifndef {guard}",
        f"#define {guard}",
        f'#include "{os.path.basename(header_path)}"',
        '#include "buffers.h"',
        "",
        f"#define {define_prefix}_MAX_SIZE ({max_size})",
    ]
    for struct_name in structs:
        size = struct_wire_size(struct_name, structs, fixed_mode=fixed_mode)
        define = struct_size_define_name(struct_name, user_prefix)
        lines.append(f"#define {define} ({size})")
    lines += [
        "",
        "#ifdef __cplusplus",
        'extern "C" {',
        "#endif",
        "",
    ]
    for struct_name in structs:
        lines.append(f"int {read_fn_name(user_prefix, struct_name)}({struct_name}* s, buffers_read_callback_t on_read, void* on_read_state);")
        lines.append(f"int {write_fn_name(user_prefix, struct_name)}(const {struct_name}* s, buffers_write_callback_t on_write, void* on_write_state);")
        if not fixed_mode:
            lines.append(f"size_t {size_fn_name(user_prefix, struct_name)}(const {struct_name}* s);")
        lines.append("")
    lines += ["#ifdef __cplusplus", "}", "#endif", f"#endif /* {guard} */", ""]
    return "\n".join(lines)


def generate_c(header_path, user_prefix, structs, fixed_mode=True, endian_suffix="_le"):
    stem = os.path.splitext(os.path.basename(header_path))[0]
    all_struct_names = set(structs.keys())
    lines = [
        '#include "buffers.h"',
        f'#include "{stem}_buffers.h"',
        "",
    ]
    enum_types = dict()

    def _note_enum(field):
        if field.get('is_enum'):
            enum_types[field['type']] = field['wire_type']

    # Collect referenced root unions (keyed by union type name) while also
    # gathering every enum that needs a read_/write_ helper: ordinary fields,
    # union discriminators, and enum-typed union members.
    root_unions = {}   # root_type -> representative union field
    for struct_name, info in structs.items():
        for field in info['fields']:
            if field.get('kind') == 'union':
                for mem in field['members']:
                    _note_enum(mem)
                if field['root_type'] is not None:
                    # Consistency of the discriminator enum across references is
                    # validated in parse_header, before any output is written.
                    root_unions.setdefault(field['root_type'], field)
            else:
                _note_enum(field)

    for enum_name, wire_type in enum_types.items():
        lines.append(gen_enum_read_fn(enum_name, wire_type, endian_suffix=endian_suffix))
        lines.append("")
        lines.append(gen_enum_write_fn(enum_name, wire_type, endian_suffix=endian_suffix))
        lines.append("")

    # Root-union helpers (static, shared across all referencing structs).
    for rt, uf in root_unions.items():
        lines.append(gen_union_read_helper(user_prefix, rt, uf, all_struct_names, fixed_mode, endian_suffix))
        lines.append("")
        lines.append(gen_union_write_helper(user_prefix, rt, uf, all_struct_names, fixed_mode, endian_suffix))
        lines.append("")
        if not fixed_mode:
            lines.append(gen_union_size_helper(user_prefix, rt, uf, all_struct_names))
            lines.append("")

    for struct_name, info in structs.items():
        lines.append(gen_read_fn(user_prefix, struct_name, info['fields'], all_struct_names, fixed_mode=fixed_mode, endian_suffix=endian_suffix))
        lines.append("")
        lines.append(gen_write_fn(user_prefix, struct_name, info['fields'], all_struct_names, fixed_mode=fixed_mode, endian_suffix=endian_suffix))
        lines.append("")
        if not fixed_mode:
            lines.append(gen_size_fn(user_prefix, struct_name, info['fields'], all_struct_names))
            lines.append("")
    return "\n".join(lines)


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

BUFFERS_H_CONTENT = r"""#ifndef HTCW_BUFFERS_H
#define HTCW_BUFFERS_H
#include <stdint.h>
#include <stdbool.h>
#include <stddef.h>
#include <wchar.h>
#include <string.h>  /* memcpy */
#ifdef __cplusplus
extern "C" {
#endif

enum {
    BUFFERS_ERROR_EOF = -2,
    BUFFERS_EOF       = -1,
    BUFFERS_SUCCESS   =  0
};

typedef int  (*buffers_read_callback_t )(void* state);
typedef int  (*buffers_write_callback_t)(uint8_t value, void* state);

/* -------------------------------------------------------------------------
 * Read/write functions - single-byte (no byte order)
 * ------------------------------------------------------------------------- */
int buffers_read_uint8_t (uint8_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int8_t  (int8_t*   result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_write_uint8_t(uint8_t   value,  buffers_write_callback_t cb, void* state);
int buffers_write_int8_t (int8_t    value,  buffers_write_callback_t cb, void* state);
/* single-byte aliases */
int buffers_read_char         (char*          result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_char(unsigned char* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_bool         (bool*          result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_write_char         (char          value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_char(unsigned char value, buffers_write_callback_t cb, void* state);
int buffers_write_bool         (bool          value, buffers_write_callback_t cb, void* state);

/* -------------------------------------------------------------------------
 * Read functions - little-endian (_le variants)
 * ------------------------------------------------------------------------- */
int buffers_read_uint16_t_le(uint16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_uint32_t_le(uint32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_uint64_t_le(uint64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int16_t_le (int16_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int32_t_le (int32_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int64_t_le (int64_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_float_le   (float*    result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_double_le  (double*   result, buffers_read_callback_t cb, void* state, int* bytes_read);
/* aliases */
int buffers_read_short_le         (short*              result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_short_le(unsigned short*     result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int_le           (int*                result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_int_le  (unsigned int*       result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_long_le          (long*               result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_long_le (unsigned long*      result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_long_long_le         (long long*          result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_long_long_le(unsigned long long* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_wchar_t_le       (wchar_t*            result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_size_t_le        (size_t*             result, buffers_read_callback_t cb, void* state, int* bytes_read);

/* -------------------------------------------------------------------------
 * Read functions - big-endian (_be variants)
 * ------------------------------------------------------------------------- */
int buffers_read_uint16_t_be(uint16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_uint32_t_be(uint32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_uint64_t_be(uint64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int16_t_be (int16_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int32_t_be (int32_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int64_t_be (int64_t*  result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_float_be   (float*    result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_double_be  (double*   result, buffers_read_callback_t cb, void* state, int* bytes_read);
/* aliases */
int buffers_read_short_be         (short*              result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_short_be(unsigned short*     result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_int_be           (int*                result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_int_be  (unsigned int*       result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_long_be          (long*               result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_long_be (unsigned long*      result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_long_long_be         (long long*          result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_unsigned_long_long_be(unsigned long long* result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_wchar_t_be       (wchar_t*            result, buffers_read_callback_t cb, void* state, int* bytes_read);
int buffers_read_size_t_be        (size_t*             result, buffers_read_callback_t cb, void* state, int* bytes_read);

/* -------------------------------------------------------------------------
 * Write functions - little-endian (_le variants)
 * ------------------------------------------------------------------------- */
int buffers_write_uint16_t_le(uint16_t value, buffers_write_callback_t cb, void* state);
int buffers_write_uint32_t_le(uint32_t value, buffers_write_callback_t cb, void* state);
int buffers_write_uint64_t_le(uint64_t value, buffers_write_callback_t cb, void* state);
int buffers_write_int16_t_le (int16_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_int32_t_le (int32_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_int64_t_le (int64_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_float_le   (float    value, buffers_write_callback_t cb, void* state);
int buffers_write_double_le  (double   value, buffers_write_callback_t cb, void* state);
/* aliases */
int buffers_write_short_le         (short              value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_short_le(unsigned short     value, buffers_write_callback_t cb, void* state);
int buffers_write_int_le           (int                value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_int_le  (unsigned int       value, buffers_write_callback_t cb, void* state);
int buffers_write_long_le          (long               value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_long_le (unsigned long      value, buffers_write_callback_t cb, void* state);
int buffers_write_long_long_le         (long long          value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_long_long_le(unsigned long long value, buffers_write_callback_t cb, void* state);
int buffers_write_wchar_t_le       (wchar_t            value, buffers_write_callback_t cb, void* state);
int buffers_write_size_t_le        (size_t             value, buffers_write_callback_t cb, void* state);

/* -------------------------------------------------------------------------
 * Write functions - big-endian
 * ------------------------------------------------------------------------- */
int buffers_write_uint16_t_be(uint16_t value, buffers_write_callback_t cb, void* state);
int buffers_write_uint32_t_be(uint32_t value, buffers_write_callback_t cb, void* state);
int buffers_write_uint64_t_be(uint64_t value, buffers_write_callback_t cb, void* state);
int buffers_write_int16_t_be (int16_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_int32_t_be (int32_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_int64_t_be (int64_t  value, buffers_write_callback_t cb, void* state);
int buffers_write_float_be   (float    value, buffers_write_callback_t cb, void* state);
int buffers_write_double_be  (double   value, buffers_write_callback_t cb, void* state);
/* aliases */
int buffers_write_short_be         (short              value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_short_be(unsigned short     value, buffers_write_callback_t cb, void* state);
int buffers_write_int_be           (int                value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_int_be  (unsigned int       value, buffers_write_callback_t cb, void* state);
int buffers_write_long_be          (long               value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_long_be (unsigned long      value, buffers_write_callback_t cb, void* state);
int buffers_write_long_long_be         (long long          value, buffers_write_callback_t cb, void* state);
int buffers_write_unsigned_long_long_be(unsigned long long value, buffers_write_callback_t cb, void* state);
int buffers_write_wchar_t_be       (wchar_t            value, buffers_write_callback_t cb, void* state);
int buffers_write_size_t_be        (size_t             value, buffers_write_callback_t cb, void* state);

#ifdef __cplusplus
}
#endif
#endif /* HTCW_BUFFERS_H */
"""

BUFFERS_C_CONTENT = r"""#include "buffers.h"

/* =========================================================================
 * Internal helpers
 * ========================================================================= */

static int read_byte(buffers_read_callback_t cb, void* state, uint8_t* out, int* bytes_read) {
    int b = cb(state);
    if (b == -1) return BUFFERS_ERROR_EOF;
    if (b  <  0) return b;
    *out = (uint8_t)b;
    if (bytes_read) ++(*bytes_read);
    return 0;
}

static int write_byte(uint8_t v, buffers_write_callback_t cb, void* state) {
    int r = cb(v, state);
    if (r < 0) return r;
    return 1;
}

/* =========================================================================
 * uint8_t  (single byte - no byte order)
 * ========================================================================= */
int buffers_read_uint8_t(uint8_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    return read_byte(cb, state, result, bytes_read);
}
int buffers_write_uint8_t(uint8_t value, buffers_write_callback_t cb, void* state) {
    return write_byte(value, cb, state);
}

/* =========================================================================
 * int8_t  (single byte - no byte order)
 * ========================================================================= */
int buffers_read_int8_t(int8_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint8_t tmp; int r = read_byte(cb, state, &tmp, bytes_read); if (r < 0) return r;
    *result = (int8_t)tmp; return 0;
}
int buffers_write_int8_t(int8_t value, buffers_write_callback_t cb, void* state) {
    return write_byte((uint8_t)value, cb, state);
}

/* =========================================================================
 * uint16_t  - little-endian: low byte first
 * ========================================================================= */
int buffers_read_uint16_t_le(uint16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint8_t lo, hi; int r;
    r = read_byte(cb, state, &lo, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &hi, bytes_read); if (r < 0) return r;
    *result = (uint16_t)((hi << 8) | lo);
    return 0;
}
int buffers_write_uint16_t_le(uint16_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = write_byte((uint8_t)(value      ), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >> 8 ), cb, state); if (r < 0) return r; total += r;
    return total;
}

/* big-endian */
int buffers_read_uint16_t_be(uint16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint8_t hi, lo; int r;
    r = read_byte(cb, state, &hi, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &lo, bytes_read); if (r < 0) return r;
    *result = (uint16_t)((hi << 8) | lo);
    return 0;
}
int buffers_write_uint16_t_be(uint16_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = write_byte((uint8_t)(value >> 8), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value     ), cb, state); if (r < 0) return r; total += r;
    return total;
}

/* =========================================================================
 * int16_t
 * ========================================================================= */
int buffers_read_int16_t_le(int16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint16_t tmp; int r = buffers_read_uint16_t_le(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int16_t)tmp; return 0;
}
int buffers_write_int16_t_le(int16_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint16_t_le((uint16_t)value, cb, state);
}
int buffers_read_int16_t_be(int16_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint16_t tmp; int r = buffers_read_uint16_t_be(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int16_t)tmp; return 0;
}
int buffers_write_int16_t_be(int16_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint16_t_be((uint16_t)value, cb, state);
}

/* =========================================================================
 * uint32_t
 * ========================================================================= */
int buffers_read_uint32_t_le(uint32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint8_t b0, b1, b2, b3; int r;
    r = read_byte(cb, state, &b0, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b1, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b2, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b3, bytes_read); if (r < 0) return r;
    *result = ((uint32_t)b3 << 24) | ((uint32_t)b2 << 16) |
              ((uint32_t)b1 <<  8) |  (uint32_t)b0;
    return 0;
}
int buffers_write_uint32_t_le(uint32_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = write_byte((uint8_t)(value      ), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >>  8), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >> 16), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >> 24), cb, state); if (r < 0) return r; total += r;
    return total;
}
int buffers_read_uint32_t_be(uint32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint8_t b0, b1, b2, b3; int r;
    r = read_byte(cb, state, &b0, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b1, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b2, bytes_read); if (r < 0) return r;
    r = read_byte(cb, state, &b3, bytes_read); if (r < 0) return r;
    *result = ((uint32_t)b0 << 24) | ((uint32_t)b1 << 16) |
              ((uint32_t)b2 <<  8) |  (uint32_t)b3;
    return 0;
}
int buffers_write_uint32_t_be(uint32_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = write_byte((uint8_t)(value >> 24), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >> 16), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value >>  8), cb, state); if (r < 0) return r; total += r;
    r = write_byte((uint8_t)(value      ), cb, state); if (r < 0) return r; total += r;
    return total;
}

/* =========================================================================
 * int32_t
 * ========================================================================= */
int buffers_read_int32_t_le(int32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t tmp; int r = buffers_read_uint32_t_le(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int32_t)tmp; return 0;
}
int buffers_write_int32_t_le(int32_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint32_t_le((uint32_t)value, cb, state);
}
int buffers_read_int32_t_be(int32_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t tmp; int r = buffers_read_uint32_t_be(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int32_t)tmp; return 0;
}
int buffers_write_int32_t_be(int32_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint32_t_be((uint32_t)value, cb, state);
}

/* =========================================================================
 * uint64_t
 * ========================================================================= */
int buffers_read_uint64_t_le(uint64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t lo, hi; int r;
    r = buffers_read_uint32_t_le(&lo, cb, state, bytes_read); if (r < 0) return r;
    r = buffers_read_uint32_t_le(&hi, cb, state, bytes_read); if (r < 0) return r;
    *result = ((uint64_t)hi << 32) | lo;
    return 0;
}
int buffers_write_uint64_t_le(uint64_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = buffers_write_uint32_t_le((uint32_t)(value      ), cb, state); if (r < 0) return r; total += r;
    r = buffers_write_uint32_t_le((uint32_t)(value >> 32), cb, state); if (r < 0) return r; total += r;
    return total;
}
int buffers_read_uint64_t_be(uint64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t hi, lo; int r;
    r = buffers_read_uint32_t_be(&hi, cb, state, bytes_read); if (r < 0) return r;
    r = buffers_read_uint32_t_be(&lo, cb, state, bytes_read); if (r < 0) return r;
    *result = ((uint64_t)hi << 32) | lo;
    return 0;
}
int buffers_write_uint64_t_be(uint64_t value, buffers_write_callback_t cb, void* state) {
    int r, total = 0;
    r = buffers_write_uint32_t_be((uint32_t)(value >> 32), cb, state); if (r < 0) return r; total += r;
    r = buffers_write_uint32_t_be((uint32_t)(value      ), cb, state); if (r < 0) return r; total += r;
    return total;
}

/* =========================================================================
 * int64_t
 * ========================================================================= */
int buffers_read_int64_t_le(int64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint64_t tmp; int r = buffers_read_uint64_t_le(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int64_t)tmp; return 0;
}
int buffers_write_int64_t_le(int64_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint64_t_le((uint64_t)value, cb, state);
}
int buffers_read_int64_t_be(int64_t* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint64_t tmp; int r = buffers_read_uint64_t_be(&tmp, cb, state, bytes_read); if (r < 0) return r;
    *result = (int64_t)tmp; return 0;
}
int buffers_write_int64_t_be(int64_t value, buffers_write_callback_t cb, void* state) {
    return buffers_write_uint64_t_be((uint64_t)value, cb, state);
}

/* =========================================================================
 * float  (IEEE 754, reinterpreted as uint32_t)
 * ========================================================================= */
int buffers_read_float_le(float* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t tmp; int r = buffers_read_uint32_t_le(&tmp, cb, state, bytes_read); if (r < 0) return r;
    memcpy(result, &tmp, sizeof(float)); return 0;
}
int buffers_write_float_le(float value, buffers_write_callback_t cb, void* state) {
    uint32_t tmp; memcpy(&tmp, &value, sizeof(float));
    return buffers_write_uint32_t_le(tmp, cb, state);
}
int buffers_read_float_be(float* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint32_t tmp; int r = buffers_read_uint32_t_be(&tmp, cb, state, bytes_read); if (r < 0) return r;
    memcpy(result, &tmp, sizeof(float)); return 0;
}
int buffers_write_float_be(float value, buffers_write_callback_t cb, void* state) {
    uint32_t tmp; memcpy(&tmp, &value, sizeof(float));
    return buffers_write_uint32_t_be(tmp, cb, state);
}

/* =========================================================================
 * double  (IEEE 754, reinterpreted as uint64_t)
 * ========================================================================= */
int buffers_read_double_le(double* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint64_t tmp; int r = buffers_read_uint64_t_le(&tmp, cb, state, bytes_read); if (r < 0) return r;
    memcpy(result, &tmp, sizeof(double)); return 0;
}
int buffers_write_double_le(double value, buffers_write_callback_t cb, void* state) {
    uint64_t tmp; memcpy(&tmp, &value, sizeof(double));
    return buffers_write_uint64_t_le(tmp, cb, state);
}
int buffers_read_double_be(double* result, buffers_read_callback_t cb, void* state, int* bytes_read) {
    uint64_t tmp; int r = buffers_read_uint64_t_be(&tmp, cb, state, bytes_read); if (r < 0) return r;
    memcpy(result, &tmp, sizeof(double)); return 0;
}
int buffers_write_double_be(double value, buffers_write_callback_t cb, void* state) {
    uint64_t tmp; memcpy(&tmp, &value, sizeof(double));
    return buffers_write_uint64_t_be(tmp, cb, state);
}

/* =========================================================================
 * Alias functions (delegate to the wire-type counterpart)
 * ========================================================================= */

int buffers_read_char(char* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int8_t((int8_t*)r, cb, s, bytes_read); }
int buffers_write_char(char v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int8_t((int8_t)v, cb, s); }

int buffers_read_unsigned_char(unsigned char* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint8_t((uint8_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_char(unsigned char v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint8_t((uint8_t)v, cb, s); }

int buffers_read_short_le(short* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int16_t_le((int16_t*)r, cb, s, bytes_read); }
int buffers_write_short_le(short v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int16_t_le((int16_t)v, cb, s); }

int buffers_read_unsigned_short_le(unsigned short* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint16_t_le((uint16_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_short_le(unsigned short v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint16_t_le((uint16_t)v, cb, s); }

int buffers_read_int_le(int* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int32_t_le((int32_t*)r, cb, s, bytes_read); }
int buffers_write_int_le(int v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int32_t_le((int32_t)v, cb, s); }

int buffers_read_unsigned_int_le(unsigned int* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint32_t_le((uint32_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_int_le(unsigned int v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_le((uint32_t)v, cb, s); }

int buffers_read_long_le(long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int32_t_le((int32_t*)r, cb, s, bytes_read); }
int buffers_write_long_le(long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int32_t_le((int32_t)v, cb, s); }

int buffers_read_unsigned_long_le(unsigned long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint32_t_le((uint32_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_long_le(unsigned long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_le((uint32_t)v, cb, s); }

int buffers_read_long_long_le(long long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int64_t_le((int64_t*)r, cb, s, bytes_read); }
int buffers_write_long_long_le(long long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int64_t_le((int64_t)v, cb, s); }

int buffers_read_unsigned_long_long_le(unsigned long long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint64_t_le((uint64_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_long_long_le(unsigned long long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint64_t_le((uint64_t)v, cb, s); }

int buffers_read_bool(bool* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    uint8_t tmp; int res = buffers_read_uint8_t(&tmp, cb, s, bytes_read); if (res < 0) return res;
    *r = tmp ? 1 : 0; return 0; }
int buffers_write_bool(bool v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint8_t(v ? 1 : 0, cb, s); }

int buffers_read_wchar_t_le(wchar_t* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int16_t_le((int16_t*)r, cb, s, bytes_read); }
int buffers_write_wchar_t_le(wchar_t v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int16_t_le((int16_t)v, cb, s); }

int buffers_read_size_t_le(size_t* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    uint32_t tmp; int res = buffers_read_uint32_t_le(&tmp, cb, s, bytes_read); if (res < 0) return res;
    *r = (size_t)tmp; return 0; }
int buffers_write_size_t_le(size_t v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_le((uint32_t)v, cb, s); }

/* -------------------------------------------------------------------------
 * Big-endian aliases
 * ------------------------------------------------------------------------- */
int buffers_read_short_be(short* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int16_t_be((int16_t*)r, cb, s, bytes_read); }
int buffers_write_short_be(short v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int16_t_be((int16_t)v, cb, s); }

int buffers_read_unsigned_short_be(unsigned short* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint16_t_be((uint16_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_short_be(unsigned short v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint16_t_be((uint16_t)v, cb, s); }

int buffers_read_int_be(int* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int32_t_be((int32_t*)r, cb, s, bytes_read); }
int buffers_write_int_be(int v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int32_t_be((int32_t)v, cb, s); }

int buffers_read_unsigned_int_be(unsigned int* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint32_t_be((uint32_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_int_be(unsigned int v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_be((uint32_t)v, cb, s); }

int buffers_read_long_be(long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int32_t_be((int32_t*)r, cb, s, bytes_read); }
int buffers_write_long_be(long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int32_t_be((int32_t)v, cb, s); }

int buffers_read_unsigned_long_be(unsigned long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint32_t_be((uint32_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_long_be(unsigned long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_be((uint32_t)v, cb, s); }

int buffers_read_long_long_be(long long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int64_t_be((int64_t*)r, cb, s, bytes_read); }
int buffers_write_long_long_be(long long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int64_t_be((int64_t)v, cb, s); }

int buffers_read_unsigned_long_long_be(unsigned long long* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_uint64_t_be((uint64_t*)r, cb, s, bytes_read); }
int buffers_write_unsigned_long_long_be(unsigned long long v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint64_t_be((uint64_t)v, cb, s); }

int buffers_read_wchar_t_be(wchar_t* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    return buffers_read_int16_t_be((int16_t*)r, cb, s, bytes_read); }
int buffers_write_wchar_t_be(wchar_t v, buffers_write_callback_t cb, void* s) {
    return buffers_write_int16_t_be((int16_t)v, cb, s); }

int buffers_read_size_t_be(size_t* r, buffers_read_callback_t cb, void* s, int* bytes_read) {
    uint32_t tmp; int res = buffers_read_uint32_t_be(&tmp, cb, s, bytes_read); if (res < 0) return res;
    *r = (size_t)tmp; return 0; }
int buffers_write_size_t_be(size_t v, buffers_write_callback_t cb, void* s) {
    return buffers_write_uint32_t_be((uint32_t)v, cb, s); }
"""


def main():
    args = sys.argv[1:]
    gen_buffers = False
    out_dir = ""
    out_h_dir = ""
    user_prefix = ""
    fixed_mode = False  # Default: variable-length (length-prefixed) serialization
    big_endian = False
    lengths_mode = False
    while args and args[0].startswith('--'):
        opt = args.pop(0)
        if opt == '--buffers':
            gen_buffers = True
        elif opt == '--out':
            if not args:
                error("--out requires an argument")
            out_dir = args.pop(0)
        elif opt == '--out_h':
            if not args:
                error("--out_h requires an argument")
            out_h_dir = args.pop(0)
        elif opt == '--prefix':
            if not args:
                error("--prefix requires an argument")
            user_prefix = args.pop(0)
        elif opt == '--fixed':
            fixed_mode = True
        elif opt == '--big-endian':
            big_endian = True
        elif opt == '--lengths':
            lengths_mode = True
        else:
            error(f"Unknown option: {opt}")

    if len(args) != 1:
        print(f"Usage: {sys.argv[0]} [--fixed] [--big-endian] [--lengths] [--buffers] [--out <dir>] [--out_h <dir>] [--prefix <pfx>] <header.h>", file=sys.stderr)
        sys.exit(1)

    if lengths_mode and fixed_mode:
        error("--lengths and --fixed are mutually exclusive")

    endian_suffix = "_be" if big_endian else "_le"

    path = args[0]
    try:
        with open(path, 'r') as f:
            text = f.read()
    except OSError as e:
        error(f"Cannot open file: {e}")

    structs, _enums = parse_header(text, lengths_mode=lengths_mode)
    if not structs:
        error("No structs found in header")

    stem = os.path.splitext(os.path.basename(path))[0]

    if len(out_dir) == 0:
        out_dir = os.path.dirname(path) or '.'
    if len(out_h_dir) == 0:
        out_h_dir = out_dir
    
    h_path = os.path.join(out_h_dir, f"{stem}_buffers.h")
    c_path = os.path.join(out_dir, f"{stem}_buffers.c")

    with open(h_path, 'w') as f:
        f.write(generate_h(path, user_prefix, structs, fixed_mode=fixed_mode))
    with open(c_path, 'w') as f:
        f.write(generate_c(path, user_prefix, structs, fixed_mode=fixed_mode, endian_suffix=endian_suffix))

    print(f"Written: {h_path}")
    print(f"Written: {c_path}")

    if gen_buffers:
        bh_path = os.path.join(out_h_dir, "buffers.h")
        bc_path = os.path.join(out_dir, "buffers.c")
        with open(bh_path, 'w') as f:
            f.write(BUFFERS_H_CONTENT.lstrip('\n'))
        with open(bc_path, 'w') as f:
            f.write(BUFFERS_C_CONTENT.lstrip('\n'))
        print(f"Written: {bh_path}")
        print(f"Written: {bc_path}")


if __name__ == '__main__':
    main()