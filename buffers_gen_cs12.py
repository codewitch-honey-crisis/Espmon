#!/usr/bin/env python3
"""
htcw_buffers serdes generation script for C#12
https://github.com/codewitch-honey-crisis/htcw_buffers

buffers_gen_cs.py - Parse wire structs from a C header and generate
                    C# read/write methods for each struct.

Usage: python buffers_gen_cs.py [--fixed] [--big-endian] [--lengths] [--friendly] [--bltable | --reorder] [--namespace <ns>] [--public] [--out <dir>] <header.h>

Options:
  --fixed            Use fixed-size serialization for strings
                    (transmit entire declared size). Without this flag,
                    strings are length-prefixed on the wire.
  --big-endian      Generate struct read/write methods using big-endian
                    serialization. Without this flag, little-endian is used.
  --lengths         Treat any size_t field that immediately precedes a fixed
                    array as the runtime element count for that array. The
                    count is serialized first (as uint32_t on the wire), then
                    only that many array elements follow. The count field is
                    HIDDEN from the C# API: on write the count is taken from
                    the array property's .Length / .Count; on read it is
                    consumed but discarded (the array's length carries it).
                    Strings (char[] / wchar_t[]) are unaffected. Mutually
                    exclusive with --fixed.
  --bltable          Emit [StructLayout(LayoutKind.Sequential, Pack = 1)] on
                    each generated struct (blittable, packed wire layout).
                    Off by default because forced Pack = 1 can misalign fields
                    and slow member access. Mutually exclusive with --reorder.
  --reorder          Emit [StructLayout(LayoutKind.Auto)] so the runtime may
                    reorder fields to reduce padding. Makes the struct
                    non-blittable. Mutually exclusive with --bltable.
  --namespace <ns>   File-scoped namespace for generated code (default: none)
  --public           Emit public visibility (default: implicit internal)
  --out <dir>        Overrides the output directory (default: input directory)
  
Outputs:
  <StemName>Buffers.cs  - partial structs + enums with TryRead/TryWrite
  Buffers.cs            - shared supporting code (namespace Htcw)

Naming:
  - snake_case, SCREAM_CASE, camelCase -> .NET conventions
    * 1-2 char words: ALL CAPS  (e.g. ip, id -> IP, ID)
    * 3+ char words: PascalCase (e.g. address -> Address)
  - _t suffix stripped from typedef names before conversion
  - TryRead/TryWrite methods have no LE/BE suffix regardless of endianness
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

# ---------------------------------------------------------------------------
# Type mapping  (C type -> C# type, wire-type -> C# type)
# ---------------------------------------------------------------------------


# Map C wire types to C# primitive types
CS_TYPE_MAP = {
    'uint8_t':  'byte',
    'uint16_t': 'ushort',
    'uint32_t': 'uint',
    'uint64_t': 'ulong',
    'int8_t':   'sbyte',
    'int16_t':  'short',
    'int32_t':  'int',
    'int64_t':  'long',
    'float':    'float',
    'double':   'double',
}

# C# keyword type -> CLR (System) type name, used when building inline-array
# helper struct names so they read e.g. "UInt32" instead of "uint". Struct
# element types (already PascalCase) fall through unchanged.
CLR_TYPE_NAMES = {
    'byte':   'Byte',   'sbyte':  'SByte',
    'short':  'Int16',  'ushort': 'UInt16',
    'int':    'Int32',  'uint':   'UInt32',
    'long':   'Int64',  'ulong':  'UInt64',
    'float':  'Single', 'double': 'Double',
    'char':   'Char',   'bool':   'Boolean',
}


WIRE_SCALAR_TYPES = set(WIRE_TYPE_SIZES.keys())

# Types that don't need BinaryPrimitives (single byte)
SINGLE_BYTE_TYPES = {'uint8_t', 'int8_t'}

# Map from original C type to preferred C# interface type, where it differs
# from the wire-derived type.  Only entries that need special handling.
CS_NATIVE_TYPE_MAP = {
    'bool':    'bool',
    'char':    'char',
    'wchar_t': 'char',
}







# ---------------------------------------------------------------------------
# .NET naming helpers
# ---------------------------------------------------------------------------

def split_words(name: str) -> list:
    """
    Split a C identifier (snake_case, SCREAM_CASE, camelCase, PascalCase)
    into a list of lowercase word strings.
    """
    # Strip leading/trailing underscores
    name = name.strip('_')
    # Replace runs of underscores with a single separator
    name = re.sub(r'_+', '_', name)
    # Insert boundary before transitions: lower->upper, upper->upper+lower
    name = re.sub(r'([a-z0-9])([A-Z])', r'\1_\2', name)
    name = re.sub(r'([A-Z]+)([A-Z][a-z])', r'\1_\2', name)
    parts = [p for p in name.split('_') if p]
    return [p.lower() for p in parts]


def dotnet_word(word: str) -> str:
    """Apply .NET casing to a single lowercase word."""
    if len(word) <= 2:
        return word.upper()
    return word.capitalize()


def to_dotnet_name(c_name: str) -> str:
    """Convert a C identifier to .NET PascalCase/ALLCAPS name."""
    # Strip trailing _t (C typedef convention)
    if c_name.endswith('_t'):
        c_name = c_name[:-2]
    words = split_words(c_name)
    if not words:
        return c_name
    parts = []
    for i, w in enumerate(words):
        # Corner case: "is"/"to" as the first word should be "Is"/"To" not "IS"/"TO"
        if i == 0 and w in ('is', 'to'):
            parts.append(w.capitalize())
        else:
            parts.append(dotnet_word(w))
    return ''.join(parts)


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------







def cs_wire_type(wire_type: str) -> str:
    return CS_TYPE_MAP.get(wire_type, wire_type)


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
# Field type helpers
# ---------------------------------------------------------------------------

def is_char_array(f: dict) -> bool:
    """char[N] -> string (UTF-8)"""
    return f['array_len'] is not None and f['type'] == 'char'

def is_wchar_array(f: dict) -> bool:
    """wchar_t[N] -> string (UTF-16)"""
    return f['array_len'] is not None and f['type'] == 'wchar_t'

def is_bool(f: dict) -> bool:
    """C bool -> C# bool (wire: byte)"""
    return f['type'] == 'bool'

def is_native_char(f: dict) -> bool:
    """Single char or wchar_t (non-array) -> C# char"""
    return f['array_len'] is None and f['type'] in ('char', 'wchar_t')

def is_struct_array(f: dict, all_struct_names: set) -> bool:
    return f['array_len'] is not None and f['wire_type'] in all_struct_names

def cs_field_type(f: dict, structs: dict) -> str:
    """
    Return the C# type for a field as declared on the class:
      - char[N]       -> string
      - wchar_t[N]    -> string
      - bool          -> bool
      - single char   -> char
      - single wchar_t-> char
      - struct T[N]   -> IList<CsName>
      - scalar[N]     -> cstype[]  (bool[N] -> bool[])
      - enum (scalar) -> EnumCsName
      - struct T      -> CsName
      - scalar        -> cstype
    """
    all_struct_names = set(structs.keys())
    wt = f['wire_type']
    arr = f['array_len']
    c_type = f['type']
    native = CS_NATIVE_TYPE_MAP.get(c_type)

    if arr is not None:
        if is_char_array(f) or is_wchar_array(f):
            return 'string'
        if is_struct_array(f, all_struct_names):
            return f"IList<{to_dotnet_name(wt)}>"
        # scalar or enum array
        if f['is_enum']:
            return f"{to_dotnet_name(f['enum_c_name'])}[]"
        if native:
            return f"{native}[]"
        return f"{cs_wire_type(wt)}[]"
    else:
        if wt in all_struct_names:
            return to_dotnet_name(wt)
        if f['is_enum']:
            return to_dotnet_name(f['enum_c_name'])
        if native:
            return native
        return cs_wire_type(wt)


# ---------------------------------------------------------------------------
# C# code generation helpers
# ---------------------------------------------------------------------------

def bp_read_le(wire_type: str, span_expr: str, offset_expr: str) -> str:
    """Return a BinaryPrimitives LE read expression for the given wire type."""
    if wire_type == 'uint8_t':
        return f"{span_expr}[{offset_expr}]"
    if wire_type == 'int8_t':
        return f"(sbyte){span_expr}[{offset_expr}]"
    cs = CS_TYPE_MAP[wire_type]
    bp_type = {
        'ushort': 'UInt16', 'short': 'Int16',
        'uint':   'UInt32', 'int':   'Int32',
        'ulong':  'UInt64', 'long':  'Int64',
        'float':  'Single', 'double': 'Double',
    }[cs]
    slice_expr = f"{span_expr}.Slice({offset_expr})" if offset_expr != '0' else span_expr
    return f"BinaryPrimitives.Read{bp_type}LittleEndian({slice_expr})"


def bp_read_be(wire_type: str, span_expr: str, offset_expr: str) -> str:
    if wire_type == 'uint8_t':
        return f"{span_expr}[{offset_expr}]"
    if wire_type == 'int8_t':
        return f"(sbyte){span_expr}[{offset_expr}]"
    cs = CS_TYPE_MAP[wire_type]
    bp_type = {
        'ushort': 'UInt16', 'short': 'Int16',
        'uint':   'UInt32', 'int':   'Int32',
        'ulong':  'UInt64', 'long':  'Int64',
        'float':  'Single', 'double': 'Double',
    }[cs]
    slice_expr = f"{span_expr}.Slice({offset_expr})" if offset_expr != '0' else span_expr
    return f"BinaryPrimitives.Read{bp_type}BigEndian({slice_expr})"


def bp_write_le(wire_type: str, span_expr: str, offset_expr: str, value_expr: str) -> str:
    if wire_type == 'uint8_t':
        return f"{span_expr}[{offset_expr}] = {value_expr};"
    if wire_type == 'int8_t':
        return f"{span_expr}[{offset_expr}] = (byte){value_expr};"
    cs = CS_TYPE_MAP[wire_type]
    bp_type = {
        'ushort': 'UInt16', 'short': 'Int16',
        'uint':   'UInt32', 'int':   'Int32',
        'ulong':  'UInt64', 'long':  'Int64',
        'float':  'Single', 'double': 'Double',
    }[cs]
    slice_expr = f"{span_expr}.Slice({offset_expr})" if offset_expr != '0' else span_expr
    return f"BinaryPrimitives.Write{bp_type}LittleEndian({slice_expr}, {value_expr});"


def bp_write_be(wire_type: str, span_expr: str, offset_expr: str, value_expr: str) -> str:
    if wire_type == 'uint8_t':
        return f"{span_expr}[{offset_expr}] = {value_expr};"
    if wire_type == 'int8_t':
        return f"{span_expr}[{offset_expr}] = (byte){value_expr};"
    cs = CS_TYPE_MAP[wire_type]
    bp_type = {
        'ushort': 'UInt16', 'short': 'Int16',
        'uint':   'UInt32', 'int':   'Int32',
        'ulong':  'UInt64', 'long':  'Int64',
        'float':  'Single', 'double': 'Double',
    }[cs]
    slice_expr = f"{span_expr}.Slice({offset_expr})" if offset_expr != '0' else span_expr
    return f"BinaryPrimitives.Write{bp_type}BigEndian({slice_expr}, {value_expr});"
# ---------------------------------------------------------------------------
# Inline-array helper registry
# ---------------------------------------------------------------------------
#
# Each distinct (element C# type, length) pair used by any struct becomes one
# [InlineArray(N)] helper struct, emitted once per file. These give us fixed
# storage embedded directly in the owning struct - no heap array.

def _sanitize_token(cs_type: str) -> str:
    return re.sub(r'[^A-Za-z0-9]', '', cs_type)


def _clr_type_name(cs_type: str) -> str:
    """Map a C# element type to the name used in an inline-array helper's
    identifier: CLR name for primitives (uint -> UInt32), sanitized as-is for
    struct element types (already PascalCase)."""
    return CLR_TYPE_NAMES.get(cs_type, _sanitize_token(cs_type))


def inline_name(reg: dict, order: list, elem_cs: str, n: int,
                prefix: str = "") -> str:
    # Name shape: {HeaderStem}Inline{ClrType}Length{N}
    #   - prefix keeps helpers from colliding across separately generated files
    #   - "Length" separates type from count so UInt32 + 1024 reads as
    #     "UInt32Length1024" rather than the ambiguous "UInt321024"
    key = (elem_cs, n)
    if key not in reg:
        name = f"{prefix}Inline{_clr_type_name(elem_cs)}Length{n}"
        reg[key] = name
        order.append((name, elem_cs, n))
    return reg[key]


def gen_inline_helpers(order: list) -> list:
    lines = []
    for name, elem_cs, n in order:
        lines.append(f"[InlineArray({n})]")
        lines.append(f"struct {name}")
        lines.append("{")
        lines.append(f"    private {elem_cs} _e0;")
        lines.append("}")
        lines.append("")
    return lines


# ---------------------------------------------------------------------------
# Per-field storage / element type helpers
# ---------------------------------------------------------------------------
#
# Storage kinds:
#   - "field"    : a plain public field IS the API (scalars, enums, nested struct)
#   - "backing"  : a private backing field with a friendly property (bool, single
#                  char/wchar_t)
#   - inline     : a private [InlineArray] field + span/friendly accessors
#                  (arrays and strings)

def is_backing_scalar(f: dict) -> bool:
    """Single (non-array) bool / char / wchar_t -> backing field + property."""
    if f['array_len'] is not None:
        return False
    return f['type'] in ('bool', 'char', 'wchar_t')


def span_elem_type(f: dict, structs: dict) -> str:
    """C# element type exposed through the *span* view of an array field."""
    wt = f['wire_type']
    if is_struct_array(f, set(structs.keys())):
        return to_dotnet_name(wt)
    if f['is_enum']:
        return to_dotnet_name(f['enum_c_name'])
    if f['type'] == 'bool':
        return 'byte'
    return cs_wire_type(wt)


def friendly_elem_type(f: dict, structs: dict) -> str:
    """C# element type exposed through the *friendly* (array) view."""
    if f['type'] == 'bool':
        return 'bool'
    return span_elem_type(f, structs)


def storage_elem_type(f: dict, structs: dict) -> str:
    """C# element type actually stored inside the [InlineArray]."""
    # char[N] UTF-8 -> byte storage; wchar_t[N] -> char storage; else span type.
    if is_char_array(f):
        return 'byte'
    if is_wchar_array(f):
        return 'char'
    return span_elem_type(f, structs)


def storage_symbol(f: dict) -> str:
    """The lvalue used in read/write cores to reach a field's storage."""
    if is_backing_scalar(f):
        return f"_{f['c_name']}"
    if f['array_len'] is not None:
        return f"_{f['c_name']}"          # inline array private field
    # plain public field
    return f['cs_name']


# ---------------------------------------------------------------------------
# Field member declarations (storage + accessors)
# ---------------------------------------------------------------------------

def gen_field_members(fields: list, structs: dict, member_vis: str,
                      reg: dict, order: list, friendly: bool,
                      fixed_mode: bool, prefix: str = "",
                      storage_attr: str = "") -> list:
    # storage_attr is prepended to every *storage* field declaration. It is ""
    # for a normal struct; for a union sub-struct it is "[FieldOffset(0)] " so
    # every member overlaps (LayoutKind.Explicit).
    all_struct_names = set(structs.keys())
    lines = []
    UR = "    [UnscopedRef] "

    for f in fields:
        if f.get('is_length_for') is not None:
            continue  # hidden count field: no storage of its own, no accessor

        # A union field in a normal struct is a single field of the generated
        # union sub-struct type. (Union members themselves are never unions.)
        if f.get('kind') == 'union':
            lines.append(f"    {storage_attr}{member_vis}{f['union_cs_type']} {f['cs_name']};")
            continue

        name = f['cs_name']
        arr = f['array_len']

        # ---- plain scalar / enum single -> public field ------------------
        if arr is None and not is_backing_scalar(f) and f['wire_type'] not in all_struct_names:
            if f['is_enum']:
                cs_t = to_dotnet_name(f['enum_c_name'])
            else:
                cs_t = cs_wire_type(f['wire_type'])
            lines.append(f"    {storage_attr}{member_vis}{cs_t} {name};")
            continue

        # ---- nested struct single -> public field ------------------------
        if arr is None and f['wire_type'] in all_struct_names:
            lines.append(f"    {storage_attr}{member_vis}{to_dotnet_name(f['wire_type'])} {name};")
            continue

        # ---- bool single -------------------------------------------------
        if arr is None and f['type'] == 'bool':
            lines.append(f"    {storage_attr}private byte _{f['c_name']};")
            lines.append(f"    {member_vis}bool {name} {{ get => _{f['c_name']} != 0; set => _{f['c_name']} = value ? (byte)1 : (byte)0; }}")
            continue

        # ---- single char (int8 wire) -------------------------------------
        if arr is None and f['type'] == 'char':
            lines.append(f"    {storage_attr}private byte _{f['c_name']};")
            lines.append(f"    {member_vis}char {name} {{ get => (char)_{f['c_name']}; set => _{f['c_name']} = (byte)value; }}")
            continue

        # ---- single wchar_t (int16 wire) ---------------------------------
        if arr is None and f['type'] == 'wchar_t':
            lines.append(f"    {storage_attr}private short _{f['c_name']};")
            lines.append(f"    {member_vis}char {name} {{ get => (char)(ushort)_{f['c_name']}; set => _{f['c_name']} = (short)value; }}")
            continue

        # ================= array / string fields ==========================
        stet = storage_elem_type(f, structs)
        inl = inline_name(reg, order, stet, arr, prefix)
        lines.append(f"    {storage_attr}private {inl} _{f['c_name']};")

        is_lp = f.get('length_field') is not None
        if is_lp:
            lines.append(f"    private int _{f['c_name']}Count;")

        # ---- UTF-8 string (char[N]) --------------------------------------
        if is_char_array(f):
            get_view = f"Buffers.TrimNullUtf8((ReadOnlySpan<byte>)_{f['c_name']})"
            all_span = f"((Span<byte>)_{f['c_name']})"
            copy_in = (f"{{ if (value.Length > {arr}) throw new ArgumentException(\"value exceeds capacity\", nameof(value)); "
                       f"value.CopyTo({all_span}); if (value.Length < {arr}) {all_span}.Slice(value.Length).Clear(); }}")
            if not friendly:
                lines.append(f"{UR}{member_vis}ReadOnlySpan<byte> {name}")
                lines.append("    {")
                lines.append(f"        get => {get_view};")
                lines.append(f"        set {copy_in}")
                lines.append("    }")
                lines.append(f"    {member_vis}string Get{name}() => Buffers.DecodeUtf8((ReadOnlySpan<byte>)_{f['c_name']});")
                lines.append(f"    {member_vis}void Set{name}(ReadOnlySpan<char> value) => Buffers.EncodeUtf8(value, {all_span});")
                lines.append(f"    {member_vis}void Set{name}(string value) => Buffers.EncodeUtf8(value.AsSpan(), {all_span});")
            else:
                lines.append(f"    {member_vis}string {name}")
                lines.append("    {")
                lines.append(f"        get => Buffers.DecodeUtf8((ReadOnlySpan<byte>)_{f['c_name']});")
                lines.append(f"        set => Buffers.EncodeUtf8(value.AsSpan(), {all_span});")
                lines.append("    }")
                lines.append(f"{UR}{member_vis}ReadOnlySpan<byte> Get{name}Span() => {get_view};")
                lines.append(f"    {member_vis}void Set{name}(ReadOnlySpan<char> value) => Buffers.EncodeUtf8(value, {all_span});")
            continue

        # ---- UTF-16 string (wchar_t[N]) ----------------------------------
        if is_wchar_array(f):
            get_view = f"Buffers.TrimNullUtf16((ReadOnlySpan<char>)_{f['c_name']})"
            all_span = f"((Span<char>)_{f['c_name']})"
            copy_in = (f"{{ int _n = Math.Min(value.Length, {arr}); value.Slice(0, _n).CopyTo({all_span}); "
                       f"if (_n < {arr}) {all_span}.Slice(_n).Clear(); }}")
            if not friendly:
                lines.append(f"{UR}{member_vis}ReadOnlySpan<char> {name}")
                lines.append("    {")
                lines.append(f"        get => {get_view};")
                lines.append(f"        set {copy_in}")
                lines.append("    }")
                lines.append(f"    {member_vis}string Get{name}() => new string({get_view});")
                lines.append(f"    {member_vis}void Set{name}(string value) => {name} = value.AsSpan();")
            else:
                lines.append(f"    {member_vis}string {name}")
                lines.append("    {")
                lines.append(f"        get => new string({get_view});")
                lines.append(f"        set {{ ReadOnlySpan<char> _v = value.AsSpan(); int _n = Math.Min(_v.Length, {arr}); _v.Slice(0, _n).CopyTo({all_span}); if (_n < {arr}) {all_span}.Slice(_n).Clear(); }}")
                lines.append("    }")
                lines.append(f"{UR}{member_vis}ReadOnlySpan<char> Get{name}Span() => {get_view};")
            continue

        # ---- scalar / enum / struct array (fixed or length-prefixed) -----
        # Getters expose a ReadOnlySpan (a read view into this instance's own
        # inline storage). They are intentionally NOT mutable spans: a mutable
        # span returned from a value type silently aliases whichever copy of the
        # struct produced it, so `list[i].Foo[0] = x` would mutate a throwaway
        # copy. Writes go exclusively through the (copying) setter.
        set_t = span_elem_type(f, structs)
        fr_t = friendly_elem_type(f, structs)
        wr_span = f"((Span<{set_t}>)_{f['c_name']})"          # writable, setter-only
        ro_all = f"((ReadOnlySpan<{set_t}>)_{f['c_name']})"   # read view (full capacity)
        if is_lp:
            ro_view = f"{ro_all}.Slice(0, _{f['c_name']}Count)"
        else:
            ro_view = ro_all

        # setter body (copies the incoming read-only span into storage)
        if is_lp:
            set_body = (f"{{ if (value.Length > {arr}) throw new ArgumentException(\"value exceeds capacity\", nameof(value)); "
                        f"value.CopyTo({wr_span}); _{f['c_name']}Count = value.Length; }}")
        else:
            set_body = (f"{{ if (value.Length > {arr}) throw new ArgumentException(\"value exceeds capacity\", nameof(value)); "
                        f"value.CopyTo({wr_span}); if (value.Length < {arr}) {wr_span}.Slice(value.Length).Clear(); }}")

        # friendly getter/setter expressions (bool needs elementwise convert)
        if f['type'] == 'bool':
            fr_get = f"Buffers.ToBoolArray({ro_view})"
            fr_set_body = f"{{ Buffers.FromBoolArray(value, {wr_span}{(', out _' + f['c_name'] + 'Count') if is_lp else ''}{(', ' + str(arr)) if not is_lp else ''}); }}"
        else:
            fr_get = f"{ro_view}.ToArray()"
            fr_set_body = set_body  # T[] converts implicitly to ReadOnlySpan<T>

        if not friendly:
            lines.append(f"{UR}{member_vis}ReadOnlySpan<{set_t}> {name}")
            lines.append("    {")
            lines.append(f"        get => {ro_view};")
            lines.append(f"        set {set_body}")
            lines.append("    }")
            lines.append(f"    {member_vis}{fr_t}[] Get{name}() => {fr_get};")
        else:
            lines.append(f"    {member_vis}{fr_t}[] {name}")
            lines.append("    {")
            lines.append(f"        get => {fr_get};")
            lines.append(f"        set {fr_set_body}")
            lines.append("    }")
            lines.append(f"{UR}{member_vis}ReadOnlySpan<{set_t}> Get{name}Span() => {ro_view};")

    return lines


# ---------------------------------------------------------------------------
# Blittable fast-path (fixed + non-big-endian only)
# ---------------------------------------------------------------------------

def _fast_path_eligible(fields, fixed_mode, big_endian):
    # The whole-struct MemoryMarshal path requires the managed layout to equal
    # the wire image. A union serializes only its active member (<= max), so any
    # struct containing one must fall back to the field-by-field switch.
    if any(f.get('kind') == 'union' for f in fields):
        return False
    return bool(fields) and fixed_mode and not big_endian


# ---------------------------------------------------------------------------
# Per-field read/write/size emission.
#
# Each helper appends the lines for a single field. `base` is the storage
# prefix: "result." (read) or "" (write/size) for a top-level field, and
# "result.<Union>." / "<Union>." for a member reached through a union field.
# This lets the union switch reuse the exact same per-member logic.
# ---------------------------------------------------------------------------

def _read_member(lines, f, base, structs, all_struct_names, bp_read,
                 fixed_mode, indent):
    inner = indent + "    "
    inner2 = inner + "    "
    name = f['cs_name']
    wt = f['wire_type']
    sz = WIRE_TYPE_SIZES.get(wt, 0)
    arr = f['array_len']
    is_struct = wt in all_struct_names
    stg = f"{base}_{f['c_name']}"

    # ----- length-prefixed array -----
    if arr is not None and f.get('length_field') is not None:
        read_count = bp_read('uint32_t', "span", "offset")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (span.Length - offset < 4) {{ bytesRead = 0; return false; }}")
        lines.append(f"{inner}int _c = (int)({read_count}); offset += 4;")
        lines.append(f"{inner}if ((uint)_c > {arr}) {{ bytesRead = 0; return false; }}")
        if is_struct_array(f, all_struct_names):
            nested = to_dotnet_name(wt)
            lines.append(f"{inner}for (int i = 0; i < _c; i++)")
            lines.append(f"{inner}{{")
            lines.append(f"{inner2}if (!{nested}.TryReadCore(span.Slice(offset), out var _it, out int _n)) {{ bytesRead = 0; return false; }}")
            lines.append(f"{inner2}{stg}[i] = _it; offset += _n;")
            lines.append(f"{inner}}}")
        else:
            lines.append(f"{inner}for (int i = 0; i < _c; i++)")
            lines.append(f"{inner}{{")
            lines.append(f"{inner2}if (span.Length - offset < {sz}) {{ bytesRead = 0; return false; }}")
            rd = bp_read(wt, "span", "offset")
            if f['is_enum']:
                lines.append(f"{inner2}{stg}[i] = ({to_dotnet_name(f['enum_c_name'])})({rd});")
            else:
                lines.append(f"{inner2}{stg}[i] = {rd};")
            lines.append(f"{inner2}offset += {sz};")
            lines.append(f"{inner}}}")
        lines.append(f"{inner}{base}_{f['c_name']}Count = _c;")
        lines.append(f"{indent}}}")
        return

    # ----- UTF-8 string -----
    if arr is not None and is_char_array(f):
        if fixed_mode:
            lines.append(f"{indent}if (span.Length - offset < {arr}) {{ bytesRead = 0; return false; }}")
            lines.append(f"{indent}span.Slice(offset, {arr}).CopyTo((Span<byte>){stg}); offset += {arr};")
        else:
            lp_wt = length_prefix_type(arr); lp_sz = WIRE_TYPE_SIZES[lp_wt]
            rd = bp_read(lp_wt, "span", "offset")
            lines.append(f"{indent}{{")
            lines.append(f"{inner}if (span.Length - offset < {lp_sz}) {{ bytesRead = 0; return false; }}")
            lines.append(f"{inner}int _l = (int)({rd}); offset += {lp_sz};")
            lines.append(f"{inner}if (_l > {arr} || span.Length - offset < _l) {{ bytesRead = 0; return false; }}")
            lines.append(f"{inner}span.Slice(offset, _l).CopyTo((Span<byte>){stg});")
            lines.append(f"{inner}((Span<byte>){stg}).Slice(_l).Clear(); offset += _l;")
            lines.append(f"{indent}}}")
        return

    # ----- UTF-16 string -----
    if arr is not None and is_wchar_array(f):
        if fixed_mode:
            lines.append(f"{indent}if (span.Length - offset < {arr * 2}) {{ bytesRead = 0; return false; }}")
            lines.append(f"{indent}for (int i = 0; i < {arr}; i++) {{ {stg}[i] = (char)({bp_read('int16_t','span','offset')}); offset += 2; }}")
        else:
            lp_wt = length_prefix_type(arr); lp_sz = WIRE_TYPE_SIZES[lp_wt]
            rd = bp_read(lp_wt, "span", "offset")
            lines.append(f"{indent}{{")
            lines.append(f"{inner}if (span.Length - offset < {lp_sz}) {{ bytesRead = 0; return false; }}")
            lines.append(f"{inner}int _l = (int)({rd}); offset += {lp_sz};")
            lines.append(f"{inner}if (_l > {arr} || span.Length - offset < _l * 2) {{ bytesRead = 0; return false; }}")
            lines.append(f"{inner}for (int i = 0; i < _l; i++) {{ {stg}[i] = (char)({bp_read('int16_t','span','offset')}); offset += 2; }}")
            lines.append(f"{inner}((Span<char>){stg}).Slice(_l).Clear();")
            lines.append(f"{indent}}}")
        return

    # ----- fixed struct array -----
    if arr is not None and is_struct_array(f, all_struct_names):
        nested = to_dotnet_name(wt)
        lines.append(f"{indent}for (int i = 0; i < {arr}; i++)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (!{nested}.TryReadCore(span.Slice(offset), out var _it, out int _n)) {{ bytesRead = 0; return false; }}")
        lines.append(f"{inner}{stg}[i] = _it; offset += _n;")
        lines.append(f"{indent}}}")
        return

    # ----- fixed scalar / enum / bool array -----
    if arr is not None:
        lines.append(f"{indent}for (int i = 0; i < {arr}; i++)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (span.Length - offset < {sz}) {{ bytesRead = 0; return false; }}")
        rd = bp_read(wt, "span", "offset")
        if f['is_enum']:
            lines.append(f"{inner}{stg}[i] = ({to_dotnet_name(f['enum_c_name'])})({rd});")
        else:
            lines.append(f"{inner}{stg}[i] = {rd};")
        lines.append(f"{inner}offset += {sz};")
        lines.append(f"{indent}}}")
        return

    # ----- single nested struct -----
    if is_struct:
        nested = to_dotnet_name(wt)
        lines.append(f"{indent}if (!{nested}.TryReadCore(span.Slice(offset), out {base}{name}, out int _n_{f['c_name']})) {{ bytesRead = 0; return false; }}")
        lines.append(f"{indent}offset += _n_{f['c_name']};")
        return

    # ----- single scalar / enum / bool / char / wchar -----
    lines.append(f"{indent}if (span.Length - offset < {sz}) {{ bytesRead = 0; return false; }}")
    rd = bp_read(wt, "span", "offset")
    if f['is_enum']:
        lines.append(f"{indent}{base}{name} = ({to_dotnet_name(f['enum_c_name'])})({rd});")
    elif f['type'] == 'bool':
        lines.append(f"{indent}{base}_{f['c_name']} = (byte)({rd});")
    elif f['type'] == 'char':
        lines.append(f"{indent}{base}_{f['c_name']} = (byte)({rd});")
    elif f['type'] == 'wchar_t':
        lines.append(f"{indent}{base}_{f['c_name']} = (short)({rd});")
    else:
        lines.append(f"{indent}{base}{name} = {rd};")
    lines.append(f"{indent}offset += {sz};")


def _emit_union_read(lines, uf, structs, all_struct_names, bp_read, fixed_mode,
                     indent):
    # The union sub-struct reads its own (private) member storage; the parent
    # just hands it the discriminator it already read.
    disc = to_dotnet_name(uf['disc_field'])
    ufield = uf['cs_name']
    var = f"_u_{ufield}"
    lines.append(f"{indent}if (!result.{ufield}.TryReadMember(result.{disc}, span.Slice(offset), out int {var})) {{ bytesRead = 0; return false; }}")
    lines.append(f"{indent}offset += {var};")


def gen_span_read_core(cs_name, fields, structs, big_endian,
                       fixed_mode=True, indent="        "):
    bp_read = bp_read_be if big_endian else bp_read_le
    all_struct_names = set(structs.keys())
    lines = []
    inner = indent + "    "

    lines.append(f"{indent}result = default;")
    if _fast_path_eligible(fields, fixed_mode, big_endian):
        lines.append(f"{indent}if (BitConverter.IsLittleEndian && Unsafe.SizeOf<{cs_name}>() == StructMaxSize)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (span.Length < StructMaxSize) {{ bytesRead = 0; return false; }}")
        lines.append(f"{inner}result = MemoryMarshal.Read<{cs_name}>(span);")
        lines.append(f"{inner}bytesRead = StructMaxSize;")
        lines.append(f"{inner}return true;")
        lines.append(f"{indent}}}")
    lines.append(f"{indent}int offset = 0;")

    for f in fields:
        if f.get('kind') == 'union':
            _emit_union_read(lines, f, structs, all_struct_names, bp_read,
                             fixed_mode, indent)
            continue
        if f.get('is_length_for') is not None:
            continue
        _read_member(lines, f, "result.", structs, all_struct_names, bp_read,
                     fixed_mode, indent)

    lines.append(f"{indent}bytesRead = offset;")
    lines.append(f"{indent}return true;")
    return lines


# ---------------------------------------------------------------------------
# Span write core  (reads inline storage of `this`)
# ---------------------------------------------------------------------------

def _write_member(lines, f, base, structs, all_struct_names, bp_write,
                  fixed_mode, indent):
    inner = indent + "    "
    inner2 = inner + "    "
    name = f['cs_name']
    wt = f['wire_type']
    sz = WIRE_TYPE_SIZES.get(wt, 0)
    arr = f['array_len']
    is_struct = wt in all_struct_names
    stg = f"{base}_{f['c_name']}"

    # ----- length-prefixed array -----
    if arr is not None and f.get('length_field') is not None:
        lines.append(f"{indent}{{")
        lines.append(f"{inner}int _c = {stg}Count;")
        lines.append(f"{inner}if ((uint)_c > {arr}) {{ bytesWritten = 0; return false; }}")
        lines.append(f"{inner}if (span.Length - offset < 4) {{ bytesWritten = 0; return false; }}")
        lines.append(f"{inner}{bp_write('uint32_t','span','offset','(uint)_c')} offset += 4;")
        if is_struct_array(f, all_struct_names):
            lines.append(f"{inner}for (int i = 0; i < _c; i++)")
            lines.append(f"{inner}{{")
            lines.append(f"{inner2}var _it = {stg}[i];")
            lines.append(f"{inner2}if (!_it.TryWriteCore(span.Slice(offset), out int _n)) {{ bytesWritten = 0; return false; }}")
            lines.append(f"{inner2}offset += _n;")
            lines.append(f"{inner}}}")
        else:
            lines.append(f"{inner}for (int i = 0; i < _c; i++)")
            lines.append(f"{inner}{{")
            lines.append(f"{inner2}if (span.Length - offset < {sz}) {{ bytesWritten = 0; return false; }}")
            val = f"({cs_wire_type(wt)}){stg}[i]" if f['is_enum'] else f"{stg}[i]"
            lines.append(f"{inner2}{bp_write(wt,'span','offset',val)} offset += {sz};")
            lines.append(f"{inner}}}")
        lines.append(f"{indent}}}")
        return

    # ----- UTF-8 string -----
    if arr is not None and is_char_array(f):
        if fixed_mode:
            lines.append(f"{indent}if (span.Length - offset < {arr}) {{ bytesWritten = 0; return false; }}")
            lines.append(f"{indent}((ReadOnlySpan<byte>){stg}).Slice(0, {arr}).CopyTo(span.Slice(offset, {arr})); offset += {arr};")
        else:
            lp_wt = length_prefix_type(arr); lp_sz = WIRE_TYPE_SIZES[lp_wt]
            lines.append(f"{indent}{{")
            lines.append(f"{inner}int _l = Buffers.TrimNullUtf8((ReadOnlySpan<byte>){stg}).Length;")
            lines.append(f"{inner}if (span.Length - offset < {lp_sz} + _l) {{ bytesWritten = 0; return false; }}")
            lines.append(f"{inner}{bp_write(lp_wt,'span','offset',f'({cs_wire_type(lp_wt)})_l')} offset += {lp_sz};")
            lines.append(f"{inner}((ReadOnlySpan<byte>){stg}).Slice(0, _l).CopyTo(span.Slice(offset, _l)); offset += _l;")
            lines.append(f"{indent}}}")
        return

    # ----- UTF-16 string -----
    if arr is not None and is_wchar_array(f):
        if fixed_mode:
            lines.append(f"{indent}if (span.Length - offset < {arr * 2}) {{ bytesWritten = 0; return false; }}")
            lines.append(f"{indent}for (int i = 0; i < {arr}; i++) {{ {bp_write('int16_t','span','offset',f'(short)((ReadOnlySpan<char>){stg})[i]')} offset += 2; }}")
        else:
            lp_wt = length_prefix_type(arr); lp_sz = WIRE_TYPE_SIZES[lp_wt]
            lines.append(f"{indent}{{")
            lines.append(f"{inner}int _l = Buffers.TrimNullUtf16((ReadOnlySpan<char>){stg}).Length;")
            lines.append(f"{inner}if (span.Length - offset < {lp_sz} + _l * 2) {{ bytesWritten = 0; return false; }}")
            lines.append(f"{inner}{bp_write(lp_wt,'span','offset',f'({cs_wire_type(lp_wt)})_l')} offset += {lp_sz};")
            lines.append(f"{inner}for (int i = 0; i < _l; i++) {{ {bp_write('int16_t','span','offset',f'(short)((ReadOnlySpan<char>){stg})[i]')} offset += 2; }}")
            lines.append(f"{indent}}}")
        return

    # ----- fixed struct array -----
    if arr is not None and is_struct_array(f, all_struct_names):
        lines.append(f"{indent}for (int i = 0; i < {arr}; i++)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}var _it = {stg}[i];")
        lines.append(f"{inner}if (!_it.TryWriteCore(span.Slice(offset), out int _n)) {{ bytesWritten = 0; return false; }}")
        lines.append(f"{inner}offset += _n;")
        lines.append(f"{indent}}}")
        return

    # ----- fixed scalar / enum / bool array -----
    if arr is not None:
        lines.append(f"{indent}for (int i = 0; i < {arr}; i++)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (span.Length - offset < {sz}) {{ bytesWritten = 0; return false; }}")
        val = f"({cs_wire_type(wt)}){stg}[i]" if f['is_enum'] else f"{stg}[i]"
        lines.append(f"{inner}{bp_write(wt,'span','offset',val)} offset += {sz};")
        lines.append(f"{indent}}}")
        return

    # ----- single nested struct -----
    if is_struct:
        lines.append(f"{indent}if (!{base}{name}.TryWriteCore(span.Slice(offset), out int _n_{f['c_name']})) {{ bytesWritten = 0; return false; }}")
        lines.append(f"{indent}offset += _n_{f['c_name']};")
        return

    # ----- single scalar / enum / bool / char / wchar -----
    lines.append(f"{indent}if (span.Length - offset < {sz}) {{ bytesWritten = 0; return false; }}")
    if f['is_enum']:
        val = f"({cs_wire_type(wt)}){base}{name}"
    elif f['type'] == 'bool':
        val = f"{base}_{f['c_name']}"
    elif f['type'] == 'char':
        val = f"{base}_{f['c_name']}"
    elif f['type'] == 'wchar_t':
        val = f"{base}_{f['c_name']}"
    else:
        val = f"{base}{name}"
    lines.append(f"{indent}{bp_write(wt,'span','offset',val)} offset += {sz};")


def _emit_union_write(lines, uf, structs, all_struct_names, bp_write,
                      fixed_mode, indent):
    disc = to_dotnet_name(uf['disc_field'])
    ufield = uf['cs_name']
    var = f"_u_{ufield}"
    lines.append(f"{indent}if (!{ufield}.TryWriteMember({disc}, span.Slice(offset), out int {var})) {{ bytesWritten = 0; return false; }}")
    lines.append(f"{indent}offset += {var};")


def gen_span_write_core(cs_name, fields, structs, big_endian,
                        fixed_mode=True, indent="        "):
    bp_write = bp_write_be if big_endian else bp_write_le
    all_struct_names = set(structs.keys())
    lines = []
    inner = indent + "    "

    if _fast_path_eligible(fields, fixed_mode, big_endian):
        lines.append(f"{indent}if (BitConverter.IsLittleEndian && Unsafe.SizeOf<{cs_name}>() == StructMaxSize)")
        lines.append(f"{indent}{{")
        lines.append(f"{inner}if (span.Length < StructMaxSize) {{ bytesWritten = 0; return false; }}")
        lines.append(f"{inner}var _self = this;")
        lines.append(f"{inner}MemoryMarshal.Write(span, in _self);")
        lines.append(f"{inner}bytesWritten = StructMaxSize;")
        lines.append(f"{inner}return true;")
        lines.append(f"{indent}}}")
    lines.append(f"{indent}int offset = 0;")

    for f in fields:
        if f.get('kind') == 'union':
            _emit_union_write(lines, f, structs, all_struct_names, bp_write,
                              fixed_mode, indent)
            continue
        if f.get('is_length_for') is not None:
            continue
        _write_member(lines, f, "", structs, all_struct_names, bp_write,
                      fixed_mode, indent)

    lines.append(f"{indent}bytesWritten = offset;")
    lines.append(f"{indent}return true;")
    return lines


# ---------------------------------------------------------------------------
# SizeOfStruct body (variable-length modes only)
# ---------------------------------------------------------------------------

def _size_member(lines, f, base, structs, all_struct_names, prefix):
    name = f['cs_name']
    wt = f['wire_type']
    sz = WIRE_TYPE_SIZES.get(wt, 0)
    arr = f['array_len']
    is_struct = wt in all_struct_names
    stg = f"{base}_{f['c_name']}"

    if arr is not None and f.get('length_field') is not None:
        if is_struct_array(f, all_struct_names):
            lines.append(f"{prefix}{{ int _c = {stg}Count; size += 4; for (int i = 0; i < _c; i++) size += {stg}[i].SizeOfStruct; }}")
        else:
            lines.append(f"{prefix}size += 4 + {stg}Count * {sz};")
        return
    if arr is not None and is_char_array(f):
        lp_sz = length_prefix_size(arr)
        lines.append(f"{prefix}size += {lp_sz} + Buffers.TrimNullUtf8((ReadOnlySpan<byte>){stg}).Length;")
        return
    if arr is not None and is_wchar_array(f):
        lp_sz = length_prefix_size(arr)
        lines.append(f"{prefix}size += {lp_sz} + Buffers.TrimNullUtf16((ReadOnlySpan<char>){stg}).Length * 2;")
        return
    if arr is not None and is_struct_array(f, all_struct_names):
        lines.append(f"{prefix}for (int i = 0; i < {arr}; i++) size += {stg}[i].SizeOfStruct;")
        return
    if arr is not None:
        lines.append(f"{prefix}size += {arr} * {sz};")
        return
    if is_struct:
        lines.append(f"{prefix}size += {base}{name}.SizeOfStruct;")
        return
    lines.append(f"{prefix}size += {sz};")


def _emit_union_size(lines, uf, structs, all_struct_names, prefix):
    disc = to_dotnet_name(uf['disc_field'])
    ufield = uf['cs_name']
    lines.append(f"{prefix}size += {ufield}.SizeOfMember({disc});")


def gen_size_of_struct_body(fields, structs, prefix="            "):
    all_struct_names = set(structs.keys())
    lines = [f"{prefix}int size = 0;"]
    for f in fields:
        if f.get('kind') == 'union':
            _emit_union_size(lines, f, structs, all_struct_names, prefix)
            continue
        if f.get('is_length_for') is not None:
            continue
        _size_member(lines, f, "", structs, all_struct_names, prefix)
    lines.append(f"{prefix}return size;")
    return lines


# ---------------------------------------------------------------------------
# Per-struct generation
# ---------------------------------------------------------------------------

def collect_union_types(structs):
    """One union field per distinct generated union type, in first-seen order.
    Root (typedef) unions collapse to a single shared type even when referenced
    by several structs; inline unions each get their own type."""
    seen = set()
    out = []
    for info in structs.values():
        for f in info['fields']:
            if f.get('kind') == 'union' and f['union_cs_type'] not in seen:
                seen.add(f['union_cs_type'])
                out.append(f)
    return out


def gen_union_member_cores(uf, structs, big_endian, fixed_mode, indent="        "):
    """The union's own serialization, driven by the discriminator. Because these
    methods live on the union struct, member access is `this.<storage>` -- one
    level, so the private [InlineArray]/backing fields are reachable and the
    span conversions are ref-safe (the parent could not reach them across the
    struct boundary)."""
    bp_read = bp_read_be if big_endian else bp_read_le
    bp_write = bp_write_be if big_endian else bp_write_le
    all_struct_names = set(structs.keys())
    enum_cs = to_dotnet_name(uf['disc_enum'])
    inner = indent + "    "
    inner2 = inner + "    "
    L = []

    def switch(head, body_for_member, default_line):
        L.append(f"{indent}switch (disc)")
        L.append(f"{indent}{{")
        for raw_case, member in zip(uf['disc_cases'], uf['members']):
            L.append(f"{inner}case {enum_cs}.{to_dotnet_name(raw_case)}:")
            L.append(f"{inner}{{")
            body_for_member(member)
            L.append(f"{inner2}break;")
            L.append(f"{inner}}}")
        L.append(f"{inner}{default_line}")
        L.append(f"{indent}}}")

    # read
    L.append(f"    internal bool TryReadMember({enum_cs} disc, ReadOnlySpan<byte> span, out int bytesRead)")
    L.append("    {")
    L.append(f"{indent}int offset = 0;")
    switch("read",
           lambda m: _read_member(L, m, "", structs, all_struct_names, bp_read, fixed_mode, inner2),
           "default: bytesRead = 0; return false;")
    L.append(f"{indent}bytesRead = offset;")
    L.append(f"{indent}return true;")
    L.append("    }")
    L.append("")

    # write
    L.append(f"    internal bool TryWriteMember({enum_cs} disc, Span<byte> span, out int bytesWritten)")
    L.append("    {")
    L.append(f"{indent}int offset = 0;")
    switch("write",
           lambda m: _write_member(L, m, "", structs, all_struct_names, bp_write, fixed_mode, inner2),
           "default: bytesWritten = 0; return false;")
    L.append(f"{indent}bytesWritten = offset;")
    L.append(f"{indent}return true;")
    L.append("    }")

    # size (variable-length modes only)
    if not fixed_mode:
        L.append("")
        L.append(f"    internal int SizeOfMember({enum_cs} disc)")
        L.append("    {")
        L.append(f"{indent}int size = 0;")
        switch("size",
               lambda m: _size_member(L, m, "", structs, all_struct_names, inner2),
               "default: break;")
        L.append(f"{indent}return size;")
        L.append("    }")
    return L


def gen_union_struct_cs(uf, structs, type_vis, member_vis, reg, order,
                        friendly, fixed_mode, prefix, big_endian=False):
    """A union is its own LayoutKind.Explicit blittable struct: every member is
    a storage field at [FieldOffset(0)] so they overlap, exactly like a C union.
    Members reuse the normal field-member emission (scalars, enums, nested
    structs, [InlineArray] strings/arrays and their span/friendly accessors).
    The struct also owns its serialization (TryReadMember/TryWriteMember/
    SizeOfMember), selected by the parent's discriminator."""
    cs = uf['union_cs_type']
    L = ["[StructLayout(LayoutKind.Explicit)]",
         f"{type_vis}partial struct {cs}",
         "{"]
    L.extend(gen_field_members(uf['members'], structs, member_vis, reg, order,
                               friendly, fixed_mode, prefix,
                               storage_attr="[FieldOffset(0)] "))
    L.append("")
    L.extend(gen_union_member_cores(uf, structs, big_endian, fixed_mode))
    L.append("}")
    return "\n".join(L)


def gen_struct_cs(struct_name, info, structs, enums, type_vis, member_vis,
                  reg, order, fixed_mode=True, big_endian=False, friendly=False,
                  prefix="", bltable=False, reorder=False):
    cs = info['cs_name']
    fields = info['fields']
    max_size = struct_wire_size(struct_name, structs, fixed_mode=fixed_mode)
    L = []
    # Layout attribute is opt-in (bltable and reorder are mutually exclusive,
    # enforced in main). Default: no attribute -> the C# default sequential
    # layout, which is faster than forcing Pack = 1 (packed fields can straddle
    # alignment boundaries and slow field access).
    if bltable:
        L.append("[StructLayout(LayoutKind.Sequential, Pack = 1)]")
    elif reorder:
        L.append("[StructLayout(LayoutKind.Auto)]")
    L.append(f"{type_vis}partial struct {cs}")
    L.append("{")
    L.append(f"    {member_vis}const int StructMaxSize = {max_size};")
    L.append("")

    if fields:
        L.extend(gen_field_members(fields, structs, member_vis, reg, order, friendly, fixed_mode, prefix))
        L.append("")
        if not fixed_mode:
            L.append(f"    {member_vis}int SizeOfStruct")
            L.append("    {")
            L.append("        get")
            L.append("        {")
            L.extend(gen_size_of_struct_body(fields, structs))
            L.append("        }")
            L.append("    }")
            L.append("")
    elif not fixed_mode:
        L.append(f"    {member_vis}int SizeOfStruct => 0;")
        L.append("")

    # cores
    L.append(f"    internal static bool TryReadCore(ReadOnlySpan<byte> span, out {cs} result, out int bytesRead)")
    L.append("    {")
    if fields:
        L.extend(gen_span_read_core(cs, fields, structs, big_endian, fixed_mode=fixed_mode))
    else:
        L.append("        result = default;")
        L.append("        bytesRead = 0;")
        L.append("        return true;")
    L.append("    }")
    L.append("")
    L.append(f"    internal bool TryWriteCore(Span<byte> span, out int bytesWritten)")
    L.append("    {")
    if fields:
        L.extend(gen_span_write_core(cs, fields, structs, big_endian, fixed_mode=fixed_mode))
    else:
        L.append("        bytesWritten = 0;")
        L.append("        return true;")
    L.append("    }")
    L.append("")

    # public span overloads
    L.append(f"    {member_vis}static bool TryRead(ReadOnlySpan<byte> span, out {cs} result, out int bytesRead)")
    L.append(f"        => TryReadCore(span, out result, out bytesRead);")
    L.append("")
    L.append(f"    {member_vis}bool TryWrite(Span<byte> destination, out int bytesWritten)")
    L.append(f"        => TryWriteCore(destination, out bytesWritten);")
    L.append("")

    # stream overloads
    L.append(f"    {member_vis}static bool TryRead(Stream stream, out {cs} result, out int bytesRead)")
    L.append("    {")
    L.append(f"        Span<byte> buf = stackalloc byte[StructMaxSize];")
    L.append(f"        int n = stream.Read(buf);")
    L.append(f"        if (n < StructMaxSize) {{ result = default; bytesRead = n; return false; }}")
    L.append(f"        return TryReadCore(buf, out result, out bytesRead);")
    L.append("    }")
    L.append("")
    L.append(f"    {member_vis}bool TryWrite(Stream stream, out int bytesWritten)")
    L.append("    {")
    L.append(f"        Span<byte> buf = stackalloc byte[StructMaxSize];")
    L.append(f"        if (!TryWriteCore(buf, out bytesWritten)) return false;")
    L.append(f"        stream.Write(buf.Slice(0, bytesWritten));")
    L.append(f"        return true;")
    L.append("    }")
    L.append("}")
    return "\n".join(L)


def gen_enum_cs(c_name, info, type_vis):
    cs = to_dotnet_name(c_name)
    backing = cs_wire_type(info['wire_type'])
    L = [f"{type_vis}enum {cs} : {backing}", "{"]
    for m, v in info['members']:
        L.append(f"    {m} = {v},")
    L.append("}")
    return "\n".join(L)


def gen_maxsize_cs(header_stem, max_size, type_vis, member_vis):
    cs = f"{to_dotnet_name(header_stem)}MaxSize"
    return f"{type_vis}struct {cs}\n{{\n    {member_vis}const int Value = {max_size};\n}}"


# ---------------------------------------------------------------------------
# File assembly
# ---------------------------------------------------------------------------

def generate_cs_file(header_path, structs, enums, namespace, is_public,
                     fixed_mode=True, big_endian=False, friendly=False,
                     bltable=False, reorder=False):
    type_vis = "public " if is_public else ""
    member_vis = "public " if is_public else "internal "
    stem = os.path.splitext(os.path.basename(header_path))[0]
    # Prefix inline-array helper names with the PascalCase header stem so they
    # don't collide with helpers generated from other headers into the same
    # namespace (e.g. interface.h -> InterfaceInlineUInt32Length1024).
    prefix = to_dotnet_name(stem)
    max_size = compute_max_wire_size(structs, fixed_mode=fixed_mode)

    reg, order = {}, []
    # generate struct bodies first so the inline registry is populated
    enum_lines = []
    for c_name, info in enums.items():
        enum_lines.append(gen_enum_cs(c_name, info, type_vis))
        enum_lines.append("")
    struct_lines = []
    for struct_name, info in structs.items():
        struct_lines.append(gen_struct_cs(struct_name, info, structs, enums,
                                           type_vis, member_vis, reg, order,
                                           fixed_mode=fixed_mode, big_endian=big_endian,
                                           friendly=friendly, prefix=prefix,
                                           bltable=bltable, reorder=reorder))
        struct_lines.append("")
    # Union sub-structs (one per distinct type; root unions shared). Generated in
    # this same phase so their inline-array helpers land in the shared registry.
    for uf in collect_union_types(structs):
        struct_lines.append(gen_union_struct_cs(uf, structs, type_vis, member_vis,
                                                reg, order, friendly, fixed_mode, prefix,
                                                big_endian=big_endian))
        struct_lines.append("")

    L = []
    L.append("// <auto-generated />")
    L.append("// Auto-generated by buffers_gen_cs_inline.py - do not edit manually.")
    L.append("#nullable disable")
    L.append("using System;")
    L.append("using System.Buffers.Binary;")
    L.append("using System.Diagnostics.CodeAnalysis;")
    L.append("using System.IO;")
    L.append("using System.Runtime.CompilerServices;")
    L.append("using System.Runtime.InteropServices;")
    L.append("using System.Text;")
    L.append("using Htcw;")
    L.append("")
    if namespace:
        L.append(f"namespace {namespace};")
        L.append("")
    L.extend(enum_lines)
    L.extend(gen_inline_helpers(order))
    L.append(gen_maxsize_cs(stem, max_size, type_vis, member_vis))
    L.append("")
    L.extend(struct_lines)
    L.append("#nullable restore")
    return "\n".join(L)


def generate_buffers_cs():
    return r'''// Auto-generated by buffers_gen_cs_inline.py - do not edit manually.
// Shared support types for wire buffer reading/writing.
#nullable disable
using System;
using System.Text;

namespace Htcw;

internal static class BuffersStatus
{
    public const int Success  =  0;
    public const int Eof      = -1;
    public const int ErrorEof = -2;
}

internal static class Buffers
{
    /// <summary>Bytes up to (not including) the first null byte.</summary>
    internal static ReadOnlySpan<byte> TrimNullUtf8(ReadOnlySpan<byte> span)
    {
        int i = span.IndexOf((byte)0);
        return i < 0 ? span : span.Slice(0, i);
    }

    /// <summary>Chars up to (not including) the first null char.</summary>
    internal static ReadOnlySpan<char> TrimNullUtf16(ReadOnlySpan<char> span)
    {
        int i = span.IndexOf('\0');
        return i < 0 ? span : span.Slice(0, i);
    }

    internal static string DecodeUtf8(ReadOnlySpan<byte> span)
        => Encoding.UTF8.GetString(TrimNullUtf8(span));

    /// <summary>Encode chars as UTF-8 into a fixed span, zero-padded, truncating
    /// only on a whole code-point boundary.</summary>
    internal static void EncodeUtf8(ReadOnlySpan<char> value, Span<byte> dest)
    {
        dest.Clear();
        if (value.IsEmpty) return;
        var encoder = Encoding.UTF8.GetEncoder();
        encoder.Convert(value, dest, flush: true,
            out int charsUsed, out int bytesUsed, out bool completed);
    }

    internal static bool[] ToBoolArray(ReadOnlySpan<byte> span)
    {
        var r = new bool[span.Length];
        for (int i = 0; i < span.Length; i++) r[i] = span[i] != 0;
        return r;
    }

    // fixed-length variant: copy into dest span, zero-fill remainder
    internal static void FromBoolArray(bool[] value, Span<byte> dest, int cap)
    {
        int n = value == null ? 0 : Math.Min(value.Length, cap);
        if (value != null && value.Length > cap)
            throw new ArgumentException("value exceeds capacity", nameof(value));
        for (int i = 0; i < n; i++) dest[i] = value[i] ? (byte)1 : (byte)0;
        for (int i = n; i < cap; i++) dest[i] = 0;
    }

    // length-prefixed variant: copy into dest span, report count
    internal static void FromBoolArray(bool[] value, Span<byte> dest, out int count)
    {
        int n = value == null ? 0 : value.Length;
        if (n > dest.Length)
            throw new ArgumentException("value exceeds capacity", nameof(value));
        for (int i = 0; i < n; i++) dest[i] = value[i] ? (byte)1 : (byte)0;
        count = n;
    }
}
#nullable restore
'''


def _decorate_field_cs(f, parent_cs):
    """Attach .NET names to a field (and, for a union, its members). Every union
    -- named or anonymous -- is nested under a parent field of a generated
    LayoutKind.Explicit sub-struct; an anonymous union's parent field is named
    'Payload'. The sub-struct type is the .NET name of a root (typedef) union,
    or '<Parent><Field>Union' for an inline union."""
    if f.get('kind') == 'union':
        if f.get('field_name'):
            f['cs_name'] = to_dotnet_name(f['field_name'])
        else:
            f['cs_name'] = 'Payload'
        if f.get('root_type'):
            f['union_cs_type'] = to_dotnet_name(f['root_type'])
        else:
            f['union_cs_type'] = f"{parent_cs}{f['cs_name']}Union"
        for m in f['members']:
            _decorate_field_cs(m, parent_cs)
        return
    f['cs_name'] = to_dotnet_name(f['c_name'])


def decorate(structs, enums):
    """Apply .NET naming to the neutral schema, in place. Naming stays in this
    generator; the shared parser hands over raw C identifiers only."""
    for name, info in structs.items():
        info['cs_name'] = to_dotnet_name(name)
        for f in info['fields']:
            _decorate_field_cs(f, info['cs_name'])
    for info in enums.values():
        info['members'] = [(to_dotnet_name(m), v) for (m, v) in info['members']]


def main():
    args = sys.argv[1:]
    namespace = None
    is_public = False
    gen_buffers = False
    out_dir = ""
    fixed_mode = False
    big_endian = False
    lengths_mode = False
    friendly = False
    bltable = False
    reorder = False
    while args and args[0].startswith('--'):
        opt = args.pop(0)
        if opt == '--namespace':
            if not args: error("--namespace requires an argument")
            namespace = args.pop(0)
        elif opt == '--public':   is_public = True
        elif opt == '--buffers':  gen_buffers = True
        elif opt == '--out':      out_dir = args.pop(0)
        elif opt == '--fixed':    fixed_mode = True
        elif opt == '--big-endian': big_endian = True
        elif opt == '--lengths':  lengths_mode = True
        elif opt == '--friendly': friendly = True
        elif opt == '--bltable':  bltable = True
        elif opt == '--reorder':  reorder = True
        else: error(f"Unknown option: {opt}")

    if len(args) != 1:
        print(f"Usage: {sys.argv[0]} [--fixed] [--big-endian] [--lengths] [--friendly] "
              f"[--bltable | --reorder] [--namespace <Ns>] [--public] [--buffers] <header.h>",
              file=sys.stderr)
        sys.exit(1)
    if lengths_mode and fixed_mode:
        error("--lengths and --fixed are mutually exclusive")
    if bltable and reorder:
        error("--bltable and --reorder are mutually exclusive")

    path = args[0]
    try:
        with open(path, 'r') as f:
            text = f.read()
    except OSError as e:
        error(f"Cannot open file: {e}")

    structs, enums = parse_header(text, lengths_mode=lengths_mode)
    decorate(structs, enums)
    if not structs:
        error("No structs found in header")

    stem = os.path.splitext(os.path.basename(path))[0]
    cs_stem = to_dotnet_name(stem)
    if len(out_dir) == 0:
        out_dir = os.path.dirname(path) or '.'
    cs_path = os.path.join(out_dir, f"{cs_stem}Buffers.cs")
    with open(cs_path, 'w') as f:
        f.write(generate_cs_file(path, structs, enums, namespace, is_public,
                                 fixed_mode=fixed_mode, big_endian=big_endian,
                                 friendly=friendly, bltable=bltable, reorder=reorder))
    print(f"Written: {cs_path}")
    if gen_buffers:
        buffers_path = os.path.join(out_dir, "Buffers.cs")
        with open(buffers_path, 'w') as f:
            f.write(generate_buffers_cs())
        print(f"Written: {buffers_path}")


if __name__ == '__main__':
    main()