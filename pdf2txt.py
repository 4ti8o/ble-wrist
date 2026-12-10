import sys, zlib, re, base64

WS = b"\x00\t\n\x0c\r "

def try_decode(raw):
    try:
        return zlib.decompress(raw)
    except Exception:
        pass
    try:
        t = re.sub(rb"\s+", b"", raw)
        if t.endswith(b"~>"): t = t[:-2]
        if t.startswith(b"<~"): t = t[2:]
        a = base64.a85decode(t, adobe=False)
        try:
            return zlib.decompress(a)
        except Exception:
            return a
    except Exception:
        return None

def parse_literal(data, i):
    # i points at '('
    n = len(data); j = i + 1; depth = 1; buf = bytearray()
    while j < n:
        c = data[j]
        if c == 0x5c:  # backslash
            if j + 1 >= n: break
            e = data[j + 1]
            if e in b"nrtbf":
                buf.append({0x6e:10,0x72:13,0x74:9,0x62:8,0x66:12}[e]); j += 2
            elif e in b"()\\":
                buf.append(e); j += 2
            elif 0x30 <= e <= 0x37:
                oct_digits = bytes([e]); j += 2
                for _ in range(2):
                    if j < n and 0x30 <= data[j] <= 0x37:
                        oct_digits += bytes([data[j]]); j += 1
                    else: break
                buf.append(int(oct_digits, 8) & 0xFF)
            elif e in (10, 13):
                j += 2
                if e == 13 and j < n and data[j] == 10: j += 1
            else:
                buf.append(e); j += 2
        elif c == 0x28:
            depth += 1; buf.append(c); j += 1
        elif c == 0x29:
            depth -= 1
            if depth == 0: j += 1; break
            buf.append(c); j += 1
        else:
            buf.append(c); j += 1
    return bytes(buf), j

def parse_hex(data, i):
    n = len(data); j = i + 1; h = []
    while j < n and data[j] != 0x3e:
        c = data[j]
        if c in WS: j += 1; continue
        h.append(chr(c)); j += 1
    j += 1
    s = "".join(h)
    if len(s) % 2: s += "0"
    try: return bytes.fromhex(s), j
    except Exception: return b"", j

def read_number(data, i):
    n = len(data); j = i
    while j < n and data[j] in b"0123456789+-.": j += 1
    try: return float(data[i:j]), j
    except Exception: return 0.0, j

def extract_content(content):
    out = []
    pending = []
    i = 0; n = len(content)
    def commit(op):
        if op in ("Tj", "'", '"'):
            strs = [t[1] for t in pending if t[0] == "s"]
            if strs: out.append(strs[-1])
        elif op == "TJ":
            parts = []
            for typ, val in pending:
                if typ == "s": parts.append(val)
                elif typ == "n" and val <= -100: parts.append(" ")
            out.append("".join(parts))
        elif op in ("Td", "TD", "T*", "ET"):
            out.append("\n")
    while i < n:
        c = content[i]
        if c == 0x28:  # (
            s, i = parse_literal(content, i); pending.append(("s", s.decode("latin-1")))
        elif c == 0x3c and i + 1 < n and content[i+1] != 0x3c:  # <hex>
            s, i = parse_hex(content, i); pending.append(("s", s.decode("latin-1")))
        elif c in (0x5b, 0x5d):  # [ ]
            pending.append(("[", chr(c))); i += 1
        elif 0x41 <= c <= 0x5a or 0x61 <= c <= 0x7a:
            j = i
            while j < n and (0x41 <= content[j] <= 0x5a or 0x61 <= content[j] <= 0x7a): j += 1
            op = content[i:j].decode("latin-1")
            if op == "T" and j < n and content[j] == 0x2a: op = "T*"; j += 1
            commit(op); pending = []; i = j
        elif c in (0x27, 0x22):
            commit(chr(c)); pending = []; i += 1
        elif c in b"+-.0123456789":
            v, i = read_number(content, i); pending.append(("n", v))
        else:
            i += 1
    return "".join(out)

def extract_pdf(path, max_pages=None):
    data = open(path, "rb").read()
    texts = []
    for m in re.finditer(rb"(?<!end)stream\r?\n", data):
        start = m.end()
        end = data.find(b"endstream", start)
        if end < 0: continue
        raw = data[start:end]
        dec = try_decode(raw)
        if not dec: continue
        if b"Tj" not in dec and b"TJ" not in dec and b"BT" not in dec: continue
        texts.append(extract_content(dec))
    text = "\n".join(texts)
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    text = re.sub(r"[ \t]+", " ", text)
    text = re.sub(r"\n{3,}", "\n\n", text)
    return text.strip()

if __name__ == "__main__":
    p = sys.argv[1]
    t = extract_pdf(p)
    out = sys.argv[2] if len(sys.argv) > 2 else None
    if out:
        open(out, "w", encoding="utf-8").write(t)
        print("wrote", out, "chars", len(t))
    else:
        print("LEN", len(t))
        print("-----")
        print(t[:800])
