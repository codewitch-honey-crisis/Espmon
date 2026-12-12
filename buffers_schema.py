"""
buffers_schema.py — shared header parser and language-neutral schema model.

This module owns everything that does NOT depend on the target language:
comment/preprocessor stripping, the brace-matching C-subset parser (structs,
enums, fixed arrays/strings, and unions with a preceding enum discriminator),
the wire-size computation, and all schema validation.

It deliberately keeps RAW C identifiers everywhere (struct names, field names,
enum names, enum member names, discriminator case labels). Each code generator
applies its own naming convention on top of this model, because the
conventions genuinely conflict across languages (C keeps snake_case, C#
PascalCases with two-letter-acronym uppercasing, JS camelCases without it).

Public entry point:
    parse_header(text, lengths_mode=False) -> (structs, enums)

structs: dict  c_name -> {"fields": [field, ...]}
enums:   dict  c_name -> {"wire_type": str, "members": [(raw_member_name, int)]}

field (ordinary):
    {"c_name", "type", "wire_type", "array_len"|None, "is_enum",
     "enum_c_name"|None, optional "length_field"/"is_length_for"}
field (union):
    {"kind": "union", "field_name"|None, "anonymous", "root_type"|None,
     "members": [field, ...], "disc_field", "disc_enum", "disc_cases": [raw]}

Wire types are the neutral vocabulary uint8_t/int16_t/float/double/... and
size_t is normalized to uint32_t on the wire.
"""

import re
import sys

SCALAR_TYPE_MAP = {
    'uint8_t':            'uint8_t',
    'uint16_t':           'uint16_t',
    'uint32_t':           'uint32_t',
    'uint64_t':           'uint64_t',
    'int8_t':             'int8_t',
    'int16_t':            'int16_t',
    'int32_t':            'int32_t',
    'int64_t':            'int64_t',
    'bool':               'uint8_t',
    'char':               'int8_t',
    'unsigned char':      'uint8_t',
    'short':              'int16_t',
    'unsigned short':     'uint16_t',
    'int':                'int32_t',
    'unsigned int':       'uint32_t',
    'long':               'int32_t',
    'unsigned long':      'uint32_t',
    'long long':          'int64_t',
    'unsigned long long': 'uint64_t',
    'float':              'float',
    'double':             'double',
    'wchar_t':            'int16_t',
    'size_t':             'uint32_t',
}


WIRE_TYPE_SIZES = {
    'uint8_t':  1,
    'uint16_t': 2,
    'uint32_t': 4,
    'uint64_t': 8,
    'int8_t':   1,
    'int16_t':  2,
    'int32_t':  4,
    'int64_t':  8,
    'float':    4,
    'double':   8,
}


def enum_wire_type(min_val: int, max_val: int) -> str:
    if min_val >= 0:
        if max_val <= 0xFF:           return 'uint8_t'
        elif max_val <= 0xFFFF:       return 'uint16_t'
        elif max_val <= 0xFFFFFFFF:   return 'uint32_t'
        else:                         return 'uint64_t'
    else:
        if   min_val >= -128         and max_val <= 127:         return 'int8_t'
        elif min_val >= -32768       and max_val <= 32767:       return 'int16_t'
        elif min_val >= -2147483648  and max_val <= 2147483647:  return 'int32_t'
        else:                                                    return 'int64_t'


def length_prefix_type(array_len: int) -> str:
    """Return the wire type for the length prefix based on array capacity."""
    if array_len < 256:
        return 'uint8_t'
    elif array_len < 65536:
        return 'uint16_t'
    elif array_len <= 0xFFFFFFFF:
        return 'uint32_t'
    else:
        error(f"Array length {array_len} exceeds UINT32_MAX")


def length_prefix_size(array_len: int) -> int:
    """Return the byte size of the length prefix for a given array capacity."""
    return WIRE_TYPE_SIZES[length_prefix_type(array_len)]


def error(msg: str) -> None:
    print(f"ERROR: {msg}", file=sys.stderr)
    sys.exit(1)


def strip_comments(text: str) -> str:
    text = re.sub(r'/\*.*?\*/', '', text, flags=re.DOTALL)
    text = re.sub(r'//[^\n]*', '', text)
    return text


def strip_preprocessor(text: str) -> str:
    text = re.sub(r'^\s*#[^\n]*(?:\\\n[^\n]*)*', '', text, flags=re.MULTILINE)
    return text


ENUM_TYPEDEF_RE = re.compile(
    r'\btypedef\s+enum\s*(?:[A-Za-z_][A-Za-z0-9_]*)?\s*'
    r'\{(?P<body>[^{}]*)\}\s*(?P<n>[A-Za-z_][A-Za-z0-9_]*)\s*;',
    re.DOTALL,
)


ENUM_RE = re.compile(
    r'\benum\s+(?P<n>[A-Za-z_][A-Za-z0-9_]*)\s*\{(?P<body>[^{}]*)\}\s*;',
    re.DOTALL,
)


_INT_LITERAL_RE = re.compile(r'^-?\s*(?:0[xX][0-9A-Fa-f]+|0[0-7]*|[1-9][0-9]*|0)$')


def parse_enums(text: str) -> dict:
    """Parse enums, returning name -> {'wire_type': str, 'members': [(name, value), ...]}.

    The ordered member list is needed so a union discriminator can map its
    enumerators, in declaration order, onto the union's members. Callers that
    only need the wire type can use enum_wire_types() below.
    """
    enums = {}
    found = []
    for m in ENUM_TYPEDEF_RE.finditer(text):
        found.append((m.group('n'), m.group('body')))
    typedef_names = {n for n, _ in found}
    for m in ENUM_RE.finditer(text):
        if m.group('n') not in typedef_names:
            found.append((m.group('n'), m.group('body')))
    for name, body in found:
        if name in enums:
            error(f"Duplicate enum name: '{name}'")
        members = []          # (enumerator_name, value) in declaration order
        current = 0
        for entry in body.split(','):
            entry = entry.strip()
            if not entry:
                continue
            if '=' in entry:
                lhs, rhs = entry.split('=', 1)
                mname = lhs.strip()
                rhs = rhs.strip()
                if not _INT_LITERAL_RE.fullmatch(rhs):
                    error(f"Enum '{name}': non-literal value '{rhs}' not supported")
                current = int(rhs, 0)
            else:
                mname = entry
            members.append((mname, current))
            current += 1
        if members:
            values = [v for _, v in members]
            enums[name] = {
                'wire_type': enum_wire_type(min(values), max(values)),
                'members': members,
            }
    return enums


def enum_wire_types(enums: dict) -> dict:
    """Reduce the rich enum dict to the legacy name -> wire_type mapping used
    for ordinary field type resolution."""
    return {name: info['wire_type'] for name, info in enums.items()}


FIELD_RE = re.compile(
    r'^\s*'
    r'(?P<type>[A-Za-z_][A-Za-z0-9_ ]*?)'
    r'\s+'
    r'(?P<n>[A-Za-z_][A-Za-z0-9_]*)'
    r'(?:\s*\[\s*(?P<len>[^\]]+)\s*\])?'
    r'\s*;',
    re.MULTILINE,
)


def resolve_type(type_str, struct_name, field_name, all_struct_names, known_enums):
    key = ' '.join(type_str.lower().split())
    if key in SCALAR_TYPE_MAP:
        return SCALAR_TYPE_MAP[key]
    if type_str in known_enums:
        return known_enums[type_str]
    if type_str in all_struct_names:
        return type_str
    error(f"Struct '{struct_name}', field '{field_name}': unsupported or unknown type '{type_str}'")


def parse_field(raw, struct_name, all_struct_names, known_enums, union_names=frozenset()):
    raw = raw.strip()
    if not raw:
        return None
    if '*' in raw:
        error(f"Struct '{struct_name}': pointer field not allowed: '{raw}'")
    m = FIELD_RE.match(raw + (';' if not raw.endswith(';') else ''))
    if not m:
        error(f"Struct '{struct_name}': cannot parse field: '{raw}'")
    type_str = ' '.join(m.group('type').split())
    name = m.group('n')
    len_str = m.group('len')
    array_len = None
    if len_str is not None:
        len_str = len_str.strip()
        if not re.fullmatch(r'\d+', len_str):
            error(f"Struct '{struct_name}', field '{name}': array length must be a literal integer, got '{len_str}'")
        array_len = int(len_str)
    # A field whose type is a root (typedef) union is a union reference, not an
    # ordinary scalar/struct field. It is realized later by pairing it with its
    # discriminator in parse_struct_body.
    if type_str in union_names:
        if array_len is not None:
            error(f"Struct '{struct_name}', field '{name}': arrays of unions are not supported")
        return {"c_name": name, "type": type_str, "array_len": None,
                "is_enum": False, "is_union_ref": True, "union_type": type_str}
    wire_type = resolve_type(type_str, struct_name, name, all_struct_names, known_enums)
    is_enum = False
    if type_str in known_enums:
        is_enum = True
    return {"c_name": name, "type": type_str, "wire_type": wire_type,
            "array_len": array_len, "is_enum": is_enum,
            "enum_c_name": (type_str if is_enum else None)}


def _brace_match(s: str, open_idx: int) -> int:
    """Given index of a '{' in s, return the index of the matching '}'.
    Errors on imbalance."""
    depth = 0
    k = open_idx
    n = len(s)
    while k < n:
        c = s[k]
        if c == '{':
            depth += 1
        elif c == '}':
            depth -= 1
            if depth == 0:
                return k
        k += 1
    error("Unbalanced braces in header")


_NESTED_DEF_RE = re.compile(r'\b(struct|union)\b')


_TRAILING_NAME_RE = re.compile(r'\s*([A-Za-z_][A-Za-z0-9_]*)?\s*;')


_OPT_TAG_RE = re.compile(r'\s*([A-Za-z_][A-Za-z0-9_]*)?\s*')


def split_struct_members(body, struct_name):
    """Split a struct body into ordered items, brace-matching nested union
    definitions. Returns a list of items, each either:
        {'kind': 'field', 'text': '<decl>'}
        {'kind': 'union', 'body': '<inner>', 'name': <field name or None>}
    A nested *struct* definition is still rejected; only nested unions are
    realized. 'struct'/'union' used merely as a type name (e.g. 'struct foo x;')
    is left inside a field decl.
    """
    items = []
    i = 0
    n = len(body)
    buf_start = 0

    def flush_fields(text):
        for raw in text.split(';'):
            raw = raw.strip()
            if raw:
                items.append({'kind': 'field', 'text': raw + ';'})

    while i < n:
        m = _NESTED_DEF_RE.search(body, i)
        if not m:
            break
        kw = m.group(1)
        tagm = _OPT_TAG_RE.match(body, m.end())
        jj = tagm.end()
        if jj < n and body[jj] == '{':
            # A nested definition block.
            if kw == 'struct':
                error(f"Struct '{struct_name}': nested struct definitions are not supported")
            flush_fields(body[buf_start:m.start()])
            close = _brace_match(body, jj)
            inner = body[jj + 1:close]
            namem = _TRAILING_NAME_RE.match(body, close + 1)
            uname = namem.group(1) if namem else None
            items.append({'kind': 'union', 'body': inner, 'name': uname})
            i = namem.end() if namem else close + 1
            buf_start = i
        else:
            # Just a type reference; keep scanning past the keyword.
            i = m.end()
    flush_fields(body[buf_start:])
    return items


def parse_union_members(body, owner_name, all_struct_names, known_enums, union_names):
    """Parse the members of a union body as ordinary field declarations.
    Nested struct/union definitions inside a union are not supported."""
    if _NESTED_DEF_RE.search(body):
        # Only reject genuine nested *definitions* ("{...}"), not type refs.
        for mm in _NESTED_DEF_RE.finditer(body):
            tagm = _OPT_TAG_RE.match(body, mm.end())
            if tagm.end() < len(body) and body[tagm.end()] == '{':
                error(f"Union '{owner_name}': nested struct/union definitions are not supported")
    members = []
    seen = set()
    for raw in body.split(';'):
        raw = raw.strip()
        if not raw:
            continue
        f = parse_field(raw + ';', owner_name, all_struct_names, known_enums, union_names)
        if f is None:
            continue
        if f.get('is_union_ref'):
            error(f"Union '{owner_name}': a union member cannot itself be a union")
        if f['c_name'] in seen:
            error(f"Union '{owner_name}': duplicate member name '{f['c_name']}'")
        seen.add(f['c_name'])
        members.append(f)
    if not members:
        error(f"Union '{owner_name}': a union with no members is not supported")
    return members


def _resolve_discriminator(prev_field, members, struct_name, union_label, enums):
    """Given the field immediately preceding a union and the union's members,
    validate and return discriminator info: (disc_field_name, enum_type,
    ordered_enumerator_names_for_cases)."""
    if prev_field is None:
        error(f"Struct '{struct_name}': union '{union_label}' has no preceding "
              f"discriminator field")
    if not prev_field.get('is_enum'):
        error(f"Struct '{struct_name}': the field preceding union '{union_label}' "
              f"('{prev_field['c_name']}') must be an enum to act as its discriminator")
    enum_type = prev_field['type']
    enumerators = enums[enum_type]['members']  # [(name, value), ...]
    if len(enumerators) < len(members):
        error(f"Struct '{struct_name}': discriminator enum '{enum_type}' has "
              f"{len(enumerators)} entries but union '{union_label}' has "
              f"{len(members)} members; it must have at least as many")
    mapped = enumerators[:len(members)]
    seen_vals = {}
    for mname, val in mapped:
        if val in seen_vals:
            error(f"Struct '{struct_name}': discriminator enum '{enum_type}' maps "
                  f"'{seen_vals[val]}' and '{mname}' to the same value {val}; the "
                  f"first {len(members)} entries must be distinct")
        seen_vals[val] = mname
    return prev_field['c_name'], enum_type, [mn for mn, _ in mapped]


def parse_struct_body(body, struct_name, all_struct_names, known_enums,
                      union_names=frozenset(), unions=None, enums=None):
    unions = unions or {}
    enums = enums or {}
    fields = []
    prev_normal = None  # last non-union field, candidate discriminator
    for item in split_struct_members(body, struct_name):
        if item['kind'] == 'field':
            fd = parse_field(item['text'], struct_name, all_struct_names,
                             known_enums, union_names)
            if fd is None:
                continue
            if fd.get('is_union_ref'):
                members = unions[fd['union_type']]['members']
                disc_name, enum_type, case_names = _resolve_discriminator(
                    prev_normal, members, struct_name, fd['c_name'], enums)
                fields.append({
                    'kind': 'union',
                    'field_name': fd['c_name'],
                    'anonymous': False,
                    'root_type': fd['union_type'],
                    'members': members,
                    'disc_field': disc_name,
                    'disc_enum': enum_type,
                    'disc_cases': case_names,
                })
                # a union does not become the discriminator for a following union
                prev_normal = None
            else:
                fields.append(fd)
                prev_normal = fd
        else:  # nested inline union
            members = parse_union_members(item['body'], struct_name,
                                          all_struct_names, known_enums, union_names)
            anonymous = item['name'] is None
            disc_label = item['name'] if item['name'] else '<anonymous>'
            disc_name, enum_type, case_names = _resolve_discriminator(
                prev_normal, members, struct_name, disc_label, enums)
            fields.append({
                'kind': 'union',
                'field_name': item['name'],
                'anonymous': anonymous,
                'root_type': None,
                'members': members,
                'disc_field': disc_name,
                'disc_enum': enum_type,
                'disc_cases': case_names,
            })
            prev_normal = None
    return fields


def apply_lengths_pairing(structs: dict, struct_name: str) -> None:
    """When --lengths is in effect, find each pattern of:
        size_t <name>;
        <T> <arr>[N];   // any non-string fixed array
    and pair them: the array gets `length_field` set to the count's name,
    and the count gets `is_length_for` set to the array's name.

    String fields (char[]/wchar_t[]) are excluded - they keep their existing
    length-prefix behavior (driven by the null terminator). The size_t must
    immediately precede the array. Pairing is consumed: a single size_t can
    only pair with the field directly following it.
    """
    fields = structs[struct_name]['fields']
    for i in range(len(fields) - 1):
        cur = fields[i]
        nxt = fields[i + 1]
        # Unions never participate in length pairing.
        if cur.get('kind') == 'union' or nxt.get('kind') == 'union':
            continue
        # The count field must be a plain (non-array, non-enum, non-struct)
        # field whose original C type is exactly 'size_t'. Strict by design.
        if cur['array_len'] is not None:
            continue
        if cur['is_enum']:
            continue
        if cur['type'] != 'size_t':
            continue
        # The next field must be a fixed-length array, and not a string
        # (strings already have their own length-prefix handling).
        if nxt['array_len'] is None:
            continue
        if _field_is_string(nxt):
            continue
        # Pair them.
        nxt['length_field'] = cur['c_name']
        cur['is_length_for'] = nxt['c_name']


_BLOCK_KW_RE = re.compile(r'\b(typedef\s+)?(struct|union)\b')


def find_top_level_blocks(text: str):
    """Brace-match top-level struct/union definitions so their bodies may
    contain nested braces (nested unions). Returns a list of dicts:
        {'pos': int, 'kind': 'struct'|'union', 'name': str, 'body': str,
         'is_typedef': bool}
    Forward declarations, plain type references, and anonymous untagged
    non-typedef blocks are skipped.
    """
    blocks = []
    i = 0
    n = len(text)
    while i < n:
        m = _BLOCK_KW_RE.search(text, i)
        if not m:
            break
        is_typedef = bool(m.group(1))
        kind = m.group(2)
        tagm = _OPT_TAG_RE.match(text, m.end())
        j = tagm.end()
        tag = tagm.group(1)
        if j >= n or text[j] != '{':
            # forward decl / type reference; advance past the keyword
            i = m.end()
            continue
        close = _brace_match(text, j)
        body = text[j + 1:close]
        namem = _TRAILING_NAME_RE.match(text, close + 1)
        typedef_name = namem.group(1) if namem else None
        end = namem.end() if namem else close + 1
        if is_typedef:
            name = typedef_name
        else:
            name = tag
        if name:  # anonymous non-typedef blocks have no usable name; skip
            blocks.append({'pos': m.start(), 'kind': kind, 'name': name,
                           'body': body, 'is_typedef': is_typedef})
        i = end
    return blocks


def parse_header(text: str, lengths_mode: bool = False) -> dict:
    text = strip_comments(text)
    text = strip_preprocessor(text)

    enums = parse_enums(text)                 # rich: name -> {wire_type, members}
    known_enums = enum_wire_types(enums)      # name -> wire_type (legacy view)

    blocks = find_top_level_blocks(text)
    struct_blocks = [b for b in blocks if b['kind'] == 'struct']
    # Only typedef'd unions get a usable type name to reference by field.
    union_blocks = [b for b in blocks if b['kind'] == 'union' and b['is_typedef']]

    all_struct_names = {b['name'] for b in struct_blocks}
    union_names = {b['name'] for b in union_blocks}

    # Parse root (typedef) union members first so struct fields can reference them.
    unions = {}
    for b in union_blocks:
        if b['name'] in unions:
            error(f"Duplicate union name: '{b['name']}'")
        members = parse_union_members(b['body'], b['name'], all_struct_names,
                                      known_enums, union_names)
        unions[b['name']] = {'members': members}

    structs = {}
    for b in sorted(struct_blocks, key=lambda x: x['pos']):
        name = b['name']
        if name in structs:
            error(f"Duplicate struct name: '{name}'")
        fields = parse_struct_body(b['body'], name, all_struct_names,
                                   known_enums, union_names, unions, enums)
        # Duplicate-name check across the struct's namespace. A named union
        # occupies one name; an anonymous union injects its member names.
        seen = set()

        def _check(nm):
            if nm in seen:
                error(f"Struct '{name}': duplicate field name '{nm}'")
            seen.add(nm)

        for f in fields:
            if f.get('kind') == 'union':
                if f['anonymous']:
                    for mem in f['members']:
                        _check(mem['c_name'])
                else:
                    _check(f['field_name'])
            else:
                _check(f['c_name'])
        structs[name] = {"fields": fields}

    if lengths_mode:
        for name in structs:
            apply_lengths_pairing(structs, name)

    # A root union realized by multiple struct fields shares one helper, so all
    # its references must agree on the discriminator enum. Validate up front,
    # before any output is produced.
    root_disc = {}
    for info in structs.values():
        for f in info['fields']:
            if f.get('kind') == 'union' and f['root_type'] is not None:
                rt = f['root_type']
                if rt in root_disc and root_disc[rt] != f['disc_enum']:
                    error(f"Union '{rt}' is referenced with two different "
                          f"discriminator enums ('{root_disc[rt]}' and "
                          f"'{f['disc_enum']}'); a shared union helper needs a "
                          f"single discriminator enum")
                root_disc[rt] = f['disc_enum']

    return structs, enums


def wire_size_of(wire_type: str, array_len, structs: dict,
                 _visiting: frozenset = frozenset(), fixed_mode: bool = True,
                 is_string: bool = False) -> int:
    """Return the wire byte size of a single field, recursing into nested structs.
    In fixed mode, arrays use their full declared size.
    In variable mode, only string arrays (char[N], wchar_t[N]) include a length
    prefix; non-string arrays always use their full declared size."""
    if wire_type in WIRE_TYPE_SIZES:
        element_size = WIRE_TYPE_SIZES[wire_type]
    elif wire_type in structs:
        if wire_type in _visiting:
            error(f"Circular struct reference detected involving '{wire_type}'")
        element_size = struct_wire_size(wire_type, structs, _visiting | {wire_type}, fixed_mode=fixed_mode)
    else:
        error(f"Cannot determine wire size for type '{wire_type}'")

    count = array_len if array_len is not None else 1
    size = element_size * count
    if not fixed_mode and array_len is not None and is_string:
        size += length_prefix_size(array_len)
    return size


def _field_is_string(f: dict) -> bool:
    """Return True if this field is a string (char[N] or wchar_t[N])."""
    return f.get('array_len') is not None and f['type'] in ('char', 'wchar_t')


def field_max_wire_size(f: dict, structs: dict, _visiting: frozenset,
                        fixed_mode: bool) -> int:
    """Worst-case wire size contribution of a single field (used for the
    per-struct _SIZE and module MAX_SIZE constants). A union contributes the
    maximum over its members; the discriminator itself is a separate ordinary
    field and is counted on its own."""
    if f.get('kind') == 'union':
        if not f['members']:
            return 0
        return max(
            field_max_wire_size(m, structs, _visiting, fixed_mode)
            for m in f['members']
        )
    return wire_size_of(f['wire_type'], f['array_len'], structs, _visiting,
                        fixed_mode=fixed_mode, is_string=_field_is_string(f))


def struct_wire_size(struct_name: str, structs: dict,
                     _visiting: frozenset = frozenset(), fixed_mode: bool = True) -> int:
    """Return the (worst-case) total wire byte size of a single instance."""
    return sum(
        field_max_wire_size(f, structs, _visiting, fixed_mode)
        for f in structs[struct_name]['fields']
    )


def compute_max_wire_size(structs: dict, fixed_mode: bool = True) -> int:
    """Return the maximum wire size across all top-level structs."""
    if not structs:
        return 0
    return max(struct_wire_size(name, structs, fixed_mode=fixed_mode) for name in structs)
