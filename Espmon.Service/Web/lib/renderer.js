// Draws Espmon screens in the browser with libespmon (the same renderer the
// desktop app uses) compiled to WebAssembly. One ScreenRenderer per canvas.
import createLibEspmon from './libespmon.js';

let modulePromise = null;
const loadModule = () => (modulePromise ??= createLibEspmon());

const CMD_SCREEN = 1, CMD_DATA = 2; // command_t in common/interface.h
// response_t (common/interface.h) as laid out in wasm32 memory:
// response_screen_t: header {int8 index, uint8 flags} @0, top @2, bottom @54 (52 bytes each)
//   entry: label[16] @0, color {a,r,g,b} @16, value1 {color, suffix[12]} @20, value2 @36
// response_data_t: top {value1 {value, scaled}, value2} @0, bottom @16 (floats)
const RESPONSE_SIZE = 108;
const MAX_DIRTY = 32;
const encoder = new TextEncoder();

export class ScreenRenderer {
  #m; #handle; #canvas; #ctx; #response; #dirties; #count;
  #pixels = 0; #bytes = 0; #width = 0; #height = 0;
  #formatKey = null;

  static async create(canvas) {
    const r = new ScreenRenderer();
    r.#m = await loadModule();
    r.#canvas = canvas;
    r.#ctx = canvas.getContext('2d');
    r.#handle = r.#m._Create();
    r.#response = r.#m._malloc(RESPONSE_SIZE);
    r.#dirties = r.#m._malloc(MAX_DIRTY * 16);
    r.#count = r.#m._malloc(4);
    return r;
  }

  /** Draws as a monochrome display would (some devices are). */
  setMonochrome(isMonochrome) {
    this.#m._SetMonochrome(this.#handle, isMonochrome ? 1 : 0);
    this.#formatKey = null;
  }

  /** Sizes the drawing. The next show() redraws the whole screen. */
  resize(width, height) {
    width = Math.max(64, Math.round(width));
    height = Math.max(48, Math.round(height));
    if (width === this.#width && height === this.#height) return;
    const m = this.#m;
    if (this.#pixels) m._free(this.#pixels);
    this.#width = width;
    this.#height = height;
    this.#bytes = width * height * 4;
    this.#pixels = m._malloc(this.#bytes);
    m.HEAPU8.fill(0, this.#pixels, this.#pixels + this.#bytes);
    this.#canvas.width = width;
    this.#canvas.height = height;
    m._SetDimensions(this.#handle, width, height);
    this.#formatKey = null; // lay the screen out again at the new size
  }

  /** Draws an evaluate result ({ format, data }). Only re-lays out when the format changed. */
  show({ format, data }) {
    if (!this.#pixels) return;
    const key = JSON.stringify(format);
    if (key !== this.#formatKey) {
      this.#writeScreen(format);
      this.#m._ClearData(this.#handle); // a new layout starts without old values
      this.#update(CMD_SCREEN);
      this.#formatKey = key;
    }
    this.#writeData(data);
    this.#update(CMD_DATA);
  }

  destroy() {
    const m = this.#m;
    m._Destroy(this.#handle);
    for (const p of [this.#pixels, this.#response, this.#dirties, this.#count]) if (p) m._free(p);
    this.#pixels = 0;
  }

  #update(cmd) {
    const m = this.#m;
    m._SetTransfer(this.#handle, this.#pixels, this.#bytes);
    m.HEAPU32[this.#count >> 2] = MAX_DIRTY;
    m._Update(this.#handle, cmd, this.#response, this.#dirties, this.#count);
    const n = m.HEAPU32[this.#count >> 2];
    // HEAPU8 is replaced when memory grows: read it fresh
    const image = new ImageData(new Uint8ClampedArray(m.HEAPU8.buffer, this.#pixels, this.#bytes).slice(), this.#width, this.#height);
    if (n === 0) { this.#ctx.putImageData(image, 0, 0); return; }
    for (let i = 0; i < n; i++) {
      const o = (this.#dirties >> 2) + i * 4;
      this.#ctx.putImageData(image, 0, 0, m.HEAP32[o], m.HEAP32[o + 1], m.HEAP32[o + 2], m.HEAP32[o + 3]);
    }
  }

  #putText(offset, text, capacity) {
    const heap = this.#m.HEAPU8;
    heap.fill(0, offset, offset + capacity);
    // Whole characters only, leaving room for the terminator (as the app does)
    let bytes = encoder.encode(text ?? '');
    let chars = [...(text ?? '')];
    while (bytes.length > capacity - 1) { chars.pop(); bytes = encoder.encode(chars.join('')); }
    heap.set(bytes, offset);
  }

  #putColor(offset, argb) {
    this.#m.HEAPU8.set([(argb >>> 24) & 255, (argb >>> 16) & 255, (argb >>> 8) & 255, argb & 255], offset);
  }

  #putEntry(offset, e) {
    this.#putText(offset, e.label, 16);
    this.#putColor(offset + 16, e.color);
    this.#putColor(offset + 20, e.value1.color);
    this.#putText(offset + 24, e.value1.suffix, 12);
    this.#putColor(offset + 36, e.value2.color);
    this.#putText(offset + 40, e.value2.suffix, 12);
  }

  #writeScreen(f) {
    const heap = this.#m.HEAPU8, r = this.#response;
    heap.fill(0, r, r + RESPONSE_SIZE);
    new DataView(heap.buffer).setInt8(r, Math.max(-128, Math.min(127, f.index)));
    heap[r + 1] = f.flags & 255;
    this.#putEntry(r + 2, f.top);
    this.#putEntry(r + 54, f.bottom);
  }

  #writeData(d) {
    const dv = new DataView(this.#m.HEAPU8.buffer), r = this.#response;
    const values = [d.top.value1, d.top.value2, d.bottom.value1, d.bottom.value2];
    values.forEach((v, i) => {
      dv.setFloat32(r + i * 8, v.value, true);
      dv.setFloat32(r + i * 8 + 4, v.scaled, true);
    });
  }
}
