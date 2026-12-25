// Espmon's screen, shared by the firmware, the desktop app and the web page. On uix 2 and gfx 3.
//
//   - PixelType is the panel's pixels, in the byte order that they're sent in.
//   - What a panel needs areas to be a multiple of is display().alignment()'s.
//   - refresh() never waits for the panel, so call it over and over. refresh(false) flushes once
//     at most.
//   - Memory comes from two gfx::allocators: one for the graph's picture, which is big and can be
//     slow, and one for what draws use.
//
// The look: a card for each section with its label on a tab, bars made of segments, and the graph on a
// card of its own. On a monochrome display there's only black and white, with hard edges, and
// nothing that needs a color to be told apart. 128x64 is the smallest that it's meant for.
//
// #define MONOXBOLD_IMPLEMENTATION and include monoxbold.hpp in exactly one .cpp file
#pragma once
#include <interface.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <gfx.hpp>
#include <misc_fixed.hpp>
#include <monoxbold.hpp>
#include <uix.hpp>

enum struct espmon_hit {
    none = -1,
    top_label,
    top_value1,
    top_value1_bar,
    top_value2,
    top_value2_bar,
    bottom_label,
    bottom_value1,
    bottom_value1_bar,
    bottom_value2,
    bottom_value2_bar,
    graph
};

namespace espmon_ui {
using color_type = gfx::rgba_pixel<32>;
using uix::spoint16;
using uix::srect16;
static constexpr int k_samples = 101;

// adds a point to a line, leaving out the ones in the middle of a level run
inline int add_point(spoint16* points, int count, spoint16 p) {
    if (count > 0 && points[count - 1].x == p.x && points[count - 1].y == p.y) return count;
    if (count >= 2 && points[count - 1].y == p.y && points[count - 2].y == p.y) --count;
    points[count] = p;
    return count + 1;
}

inline srect16 rect(int x1, int y1, int x2, int y2) { return srect16(int16_t(x1), int16_t(y1), int16_t(x2), int16_t(y2)); }
inline int red(color_type c) { return c.template channel<gfx::channel_name::R>(); }
inline int green(color_type c) { return c.template channel<gfx::channel_name::G>(); }
inline int blue(color_type c) { return c.template channel<gfx::channel_name::B>(); }
inline color_type with_alpha(color_type c, int a) { return color_type(uint8_t(red(c)), uint8_t(green(c)), uint8_t(blue(c)), uint8_t(a)); }
// from a to b, in 256ths
inline color_type mix(color_type a, color_type b, int t) {
    return color_type(uint8_t(red(a) + (red(b) - red(a)) * t / 256), uint8_t(green(a) + (green(b) - green(a)) * t / 256), uint8_t(blue(a) + (blue(b) - blue(a)) * t / 256), 255);
}
inline color_type white() { return color_type(255, 255, 255, 255); }
inline color_type black() { return color_type(0, 0, 0, 255); }
inline color_type back_color() { return color_type(10, 12, 17, 255); }
inline color_type card_color() { return color_type(24, 28, 37, 255); }
inline color_type grid_color() { return color_type(42, 48, 61, 255); }
// green to yellow to orange to red, for i of n
inline color_type heat(int i, int n) {
    const color_type stops[] = {color_type(40, 200, 90, 255), color_type(250, 205, 40, 255), color_type(250, 120, 30, 255), color_type(230, 35, 45, 255)};
    static const int at[] = {0, 128, 200, 256};
    const int t = n > 1 ? i * 256 / (n - 1) : 0;
    int k = 0;
    while (k < 2 && t > at[k + 1]) ++k;
    return mix(stops[k], stops[k + 1], (t - at[k]) * 256 / (at[k + 1] - at[k]));
}

// A bar made of segments, with a row of green to red ones under them if it's a gradient, and the
// value's history over it if there's no graph. If it's monochrome it's a plain bar with an outline.
template <typename SurfaceType>
class bar final : public uix::control<SurfaceType> {
    using pixel_type = typename SurfaceType::pixel_type;
    color_type m_color;
    bool m_gradient, m_mono;
    float m_value;
    const uix::graph_line* m_history;
    spoint16* m_points;
    gfx::draw_cache* m_cache;

    int width() const { return this->dimensions().width; }
    int height() const { return this->dimensions().height; }
    int segments() const { return width() >= 400 ? 44 : width() >= 250 ? 36 : 24; }
    int space() const { return width() >= 250 ? 3 : 2; }
    // where a segment begins. The one after the last is where the next would
    int segment_x(int i) const { return i * (width() + space()) / segments(); }
    int lit(float value) const { return int(value * segments() + .5f); }
    // the space around a monochrome one's fill, with its outline
    int inset() const { return height() >= 10 ? 2 : 1; }
    int filled(float value) const { return int(lroundf(value * (width() - 2 * inset()))); }

    // the history's points, in a box
    int history_points(int x1, int y1, int x2, int y2) {
        const int n = int(m_history->size());
        int count = 0;
        for (int i = 0; i < n; ++i)
            count = add_point(m_points, count, spoint16(int16_t(x1 + (i * (x2 - x1) + (k_samples - 1) / 2) / (k_samples - 1)), int16_t(y1 + ((255 - (*m_history)[size_t(i)]) * (y2 - y1) + 127) / 255)));
        return count;
    }
    void paint_mono(SurfaceType& to, const srect16& clip) {
        const pixel_type on = gfx::convert<pixel_type>(white()), off = gfx::convert<pixel_type>(black());
        const int w = width(), h = height(), in = inset(), split = in + filled(m_value);  // the first column that isn't filled
        (void)gfx::draw::fast_filled_rectangle(to, clip, off);
        (void)gfx::draw::fast_rectangle(to, rect(0, 0, w - 1, h - 1), on, clip);
        if (split > in) (void)gfx::draw::fast_filled_rectangle(to, rect(in, in, split - 1, h - 1 - in), on, clip);
        // (a line in one that's this thin would only look like dirt)
        if (h < 16 || m_history == nullptr || m_history->size() < 2) return;
        const gfx::const_spath16 path(size_t(history_points(in, in + 1, w - 1 - in, h - 2 - in)), m_points);
        const srect16 over = rect(in, in, split - 1, h - 1 - in), past = rect(split, in, w - 1 - in, h - 1 - in);
        if (split > in && over.intersects(clip)) (void)gfx::draw::fast_polyline(to, path, off, over.crop(clip));
        if (split <= w - 1 - in && past.intersects(clip)) (void)gfx::draw::fast_polyline(to, path, on, past.crop(clip));
    }

   protected:
    void on_paint(SurfaceType& to, const uix::paint_context& context) override {
        const srect16& clip = context.clip;
        if (m_mono) {
            paint_mono(to, clip);
            return;
        }
        const int h = height(), n = segments(), on = lit(m_value), bottom = m_gradient ? h * 2 / 3 - 1 : h - 1, radius = h < 20 ? 1 : 2;
        const color_type dim = mix(back_color(), m_color, 51), tip = mix(m_color, white(), 115);
        for (int i = 0; i < n; ++i) {
            const int x1 = segment_x(i), x2 = segment_x(i + 1) - space() - 1;
            if (x2 < clip.x1) continue;
            if (x1 > clip.x2) break;
            if (clip.y1 <= bottom) (void)gfx::draw::filled_rounded_rectangle(to, rect(x1, 0, x2, bottom), i >= on ? dim : i == on - 1 ? tip : m_color, radius, *m_cache, clip);
            if (m_gradient && clip.y2 > bottom) {
                const color_type c = heat(i, n);
                (void)gfx::draw::filled_rounded_rectangle(to, rect(x1, bottom + (h < 20 ? 2 : 3), x2, h - 1), i < on ? c : mix(back_color(), c, 72), radius - 1, *m_cache, clip);
            }
        }
        if (m_history == nullptr || m_history->size() < 2) return;
        const int w = width(), split = segment_x(on), pad = 2 + h / 14;
        const gfx::const_spath16 path(size_t(history_points(0, pad, w - 1, bottom - pad)), m_points);
        const gfx::coord thickness = h < 26 ? 1.f : float(h) / 26.f;
        // black over the part that's lit, and the bar's color past it
        const srect16 over = rect(0, 0, split - 1, bottom), past = rect(split, 0, w - 1, bottom);
        if (split > 0 && over.intersects(clip)) (void)gfx::draw::polyline(to, path, color_type(0, 0, 0, 200), thickness, gfx::line_cap::butt, gfx::line_join::round, 4, *m_cache, over.crop(clip));
        if (split < w && past.intersects(clip)) (void)gfx::draw::polyline(to, path, m_color, thickness, gfx::line_cap::butt, gfx::line_join::round, 4, *m_cache, past.crop(clip));
    }

   public:
    bar(spoint16* points, gfx::draw_cache& cache) : m_color(0, 128, 0, 255), m_gradient(false), m_mono(false), m_value(0), m_history(nullptr), m_points(points), m_cache(&cache) {}
    // (what's between the segments is the card's)
    bool opaque() const override { return m_mono; }
    void value(float value) {
        value = value < 0.f ? 0.f : value > 1.f ? 1.f : value;
        if (value == m_value) return;
        // only what's different is drawn again
        int from = m_mono ? inset() + filled(m_value) : lit(m_value), to = m_mono ? inset() + filled(value) : lit(value);
        m_value = value;
        if (from == to) return;
        if (from > to) {
            const int t = from;
            from = to;
            to = t;
        }
        if (!m_mono) {
            // (the last one that was lit has a color of its own)
            from = segment_x(from > 0 ? from - 1 : 0);
            to = segment_x(to);
        }
        this->invalidate(rect(from, 0, to - 1, height() - 1));
    }
    void gradient(bool value) {
        if (value == m_gradient) return;
        m_gradient = value;
        this->invalidate();
    }
    void monochrome(bool value) {
        if (value == m_mono) return;
        m_mono = value;
        this->invalidate();
    }
    void color(color_type value) {
        if (value == m_color) return;
        m_color = value;
        if (!m_mono) this->invalidate();
    }
    void line(const uix::graph_line* value) {
        if (value == m_history) return;
        m_history = value;
        this->invalidate();
    }
    bool has_line() const { return m_history != nullptr; }
};

// The graph: lines with a fill that fades under them, on a card. They go to the right until they
// get there, and then they scroll.
//
// If the allocator has the memory (its size, in the display's pixels), what's drawn is kept in a ring, and a
// sample only draws the end of the lines. For that, a pixel mustn't depend on samples that aren't
// near it. So the fill fades with the height, and a sample's place is worked out from how many there have
// ever been, so that it's the same distance from its neighbors for as long as it's there.
template <typename SurfaceType>
class plot final : public uix::control<SurfaceType> {
    using pixel_type = typename SurfaceType::pixel_type;
    using bitmap_type = gfx::bitmap<pixel_type>;
    static constexpr int k_lines = 4;
    static constexpr int k_steps = k_samples - 1;
    uix::graph_line* m_lines;
    color_type m_colors[k_lines];
    gfx::draw_cache* m_cache;
    gfx::allocator* m_alloc;
    void* m_memory;
    size_t m_memory_size;
    bitmap_type m_ring;
    int m_turn;       // the ring's column that's drawn first
    int32_t m_total;  // samples since it was cleared
    int32_t m_drawn;  // how many of them are in the ring
    bool m_stale, m_failed, m_mono;

    int inset() const { return m_mono ? 2 : this->dimensions().height < 80 ? 3 : 6; }
    // what the lines are in
    int inner_width() const { return this->dimensions().width - 2 * inset(); }
    int inner_height() const { return this->dimensions().height - 2 * inset(); }
    gfx::coord thickness() const {
        const int h = this->dimensions().height;
        return h < 80 ? 1.4f : h < 160 ? 2.f : 3.f;
    }
    // how far a sample is from the first there ever was
    int32_t place(int32_t sample) const { return int32_t(int64_t(sample) * (inner_width() - 1) / k_steps); }
    static int32_t oldest(int32_t total) { return total > k_samples ? total - k_samples : 0; }
    void release() {
        if (m_memory != nullptr) m_alloc->deallocate(m_alloc->state, m_memory, m_memory_size);
        m_memory = nullptr;
        m_memory_size = 0;
        m_failed = false;
        m_stale = true;
    }
    bool reserve() {
        if (m_memory != nullptr) return true;
        if (m_failed) return false;
        const uix::size16 d{uint16_t(inner_width()), uint16_t(inner_height())};
        const size_t size = size_t(bitmap_type::sizeof_buffer(d));
        m_memory = m_alloc->allocate(m_alloc->state, size, gfx::max_align);
        if (m_memory == nullptr) {
            m_failed = true;
            return false;
        }
        m_memory_size = size;
        m_ring = bitmap_type(d, m_memory);
        m_stale = true;
        return true;
    }
    // Draws columns x1 to x2 of the inside, moved by (dx, dy). clip is in the destination
    template <typename Destination>
    void draw_columns(Destination& to, int x1, int x2, int dx, int dy, const srect16& clip) {
        const int w = inner_width(), h = inner_height();
        const srect16 part = rect(x1 + dx, dy, x2 + dx, dy + h - 1);
        if (!part.intersects(clip)) return;
        const srect16 area = part.crop(clip);
        (void)gfx::draw::fast_filled_rectangle(to, area, gfx::convert<pixel_type>(card_color()));
        for (int i = 1; i < 4; ++i) (void)gfx::draw::fast_line(to, rect(dx, dy + (h - 1) * i / 4, dx + w - 1, dy + (h - 1) * i / 4), gfx::convert<pixel_type>(grid_color()), area);
        const int32_t first = oldest(m_total), origin = place(first);
        const int n = int(m_total - first), by = (w - 1) / k_steps > 0 ? (w - 1) / k_steps : 1, pad = int(thickness().raw >> 8) + 2;
        // (from far enough back that the joins at the edge are the same ones)
        int from = (x1 - pad) * k_steps / (w - 1) - 2 - (by > 1 ? 0 : 2);
        if (from < 0) from = 0;
        if (n - from < 2) return;
        for (int k = 0; k < k_lines; ++k) {
            const uix::graph_line& line = m_lines[k];
            spoint16 points[k_samples + 2];
            int count = 0;
            for (int i = from; i < n; ++i) {
                const int x = int(place(first + i) - origin), y = ((255 - line[size_t(i)]) * (h - 1) + 127) / 255;
                points[count++] = spoint16(int16_t(x + dx), int16_t(y + dy));
                if (x > x2 + 2 * by + pad) break;
            }
            if (count < 2) continue;
            const spoint16 last = points[count - 1];
            points[count] = spoint16(last.x, int16_t(dy + h - 1));
            points[count + 1] = spoint16(points[0].x, int16_t(dy + h - 1));
            const gfx::gradient_stop<color_type> fade[] = {{0.f, with_alpha(m_colors[k], 125)}, {1.f, with_alpha(m_colors[k], 0)}};
            (void)gfx::draw::filled_polygon(to, gfx::const_spath16(size_t(count + 2), points), gfx::linear_gradient(spoint16(0, int16_t(dy)), spoint16(0, int16_t(dy + h - 1)), fade), gfx::fill_rule::non_zero, *m_cache, area);
            (void)gfx::draw::polyline(to, gfx::const_spath16(size_t(count), points), m_colors[k], thickness(), gfx::line_cap::butt, gfx::line_join::bevel, 4, *m_cache, area);
        }
    }
    void update_ring() {
        if (!m_stale && m_drawn == m_total) return;
        const int w = inner_width(), h = inner_height();
        const srect16 all = rect(0, 0, w - 1, h - 1);
        const int32_t origin = place(oldest(m_total)), was = place(oldest(m_drawn));
        const int moved = int(origin - was);
        // where the newest sample that's in it is now, less what the next one changes of it
        const int x1 = m_stale || m_drawn < 2 || moved >= w ? 0 : int(place(m_drawn - 1) - origin) - int(thickness().raw >> 8) - 2;
        if (x1 <= 0) {
            m_turn = 0;
            draw_columns(m_ring, 0, w - 1, 0, 0, all);
        } else {
            m_turn = (m_turn + moved) % w;
            const int split = w - m_turn;  // the first column that's at the ring's other end
            if (x1 < split) draw_columns(m_ring, x1, split - 1, m_turn, 0, all);
            if (split < w) draw_columns(m_ring, x1 > split ? x1 : split, w - 1, m_turn - w, 0, all);
        }
        m_drawn = m_total;
        m_stale = false;
    }
    void paint_mono(SurfaceType& to, const srect16& clip) {
        const pixel_type on = gfx::convert<pixel_type>(white());
        const int w = this->dimensions().width, h = this->dimensions().height, in = inset(), iw = inner_width(), ih = inner_height();
        (void)gfx::draw::fast_filled_rectangle(to, clip, gfx::convert<pixel_type>(black()));
        (void)gfx::draw::fast_rectangle(to, rect(0, 0, w - 1, h - 1), on, clip);
        for (int i = 1; i < 4; ++i)
            for (int x = 4; x < w - 2; x += 8) (void)gfx::draw::fast_point(to, spoint16(int16_t(x), int16_t(h * i / 4)), on, clip);
        for (int k = 0; k < k_lines; ++k) {
            const uix::graph_line& line = m_lines[k];
            const int n = int(line.size()), extra = k == 2 ? (h < 80 ? 1 : 2) : 0;
            if (n < 2) continue;
            int before = -1;
            for (int x = 0; x < iw; ++x) {
                const int at = x * k_steps * 16 / (iw - 1), i = at >> 4, part = at & 15;
                if (i >= n || (part != 0 && i + 1 >= n)) break;
                const int a = line[size_t(i)], b = part != 0 ? line[size_t(i + 1)] : a, y = in + (255 - (a * (16 - part) + b * part) / 16) * (ih - 1) / 255;
                // up or down to it from the last one
                const int y1 = before < 0 || before >= y ? y : before + 1, y2 = before <= y ? y : before - 1;
                before = y;
                // Solid, dotted, thick and dashed, as there are no colors to tell them apart by
                if ((k == 1 && x % 4 >= 2) || (k == 3 && x % 9 >= 6)) continue;
                const int bottom = y2 + extra < h - in ? y2 + extra : h - in - 1;
                (void)gfx::draw::fast_filled_rectangle(to, rect(in + x, y1, in + x, bottom), on, clip);
            }
        }
    }

   protected:
    void on_resize() override { release(); }
    void on_paint(SurfaceType& to, const uix::paint_context& context) override {
        const srect16& clip = context.clip;
        const int w = this->dimensions().width, h = this->dimensions().height, in = inset(), iw = inner_width(), ih = inner_height();
        if (iw < 8 || ih < 8) return;
        if (m_mono) {
            paint_mono(to, clip);
            return;
        }
        // the card, where the inside doesn't cover it
        const srect16 edges[] = {rect(0, 0, w - 1, in - 1), rect(0, h - in, w - 1, h - 1), rect(0, in, in - 1, h - 1 - in), rect(w - in, in, w - 1, h - 1 - in)};
        for (const srect16& edge : edges)
            if (edge.intersects(clip)) (void)gfx::draw::filled_rounded_rectangle(to, rect(0, 0, w - 1, h - 1), card_color(), h < 80 ? 4 : 8, *m_cache, edge.crop(clip));
        if (reserve()) {
            update_ring();
            const int first = iw - m_turn;
            (void)gfx::draw::copy(to, spoint16(int16_t(in), int16_t(in)), m_ring, gfx::rect16(uint16_t(m_turn), 0, uint16_t(iw - 1), uint16_t(ih - 1)), gfx::copy_mode::replace, clip);
            if (m_turn > 0) (void)gfx::draw::copy(to, spoint16(int16_t(in + first), int16_t(in)), m_ring, gfx::rect16(0, 0, uint16_t(m_turn - 1), uint16_t(ih - 1)), gfx::copy_mode::replace, clip);
        } else {
            draw_columns(to, 0, iw - 1, in, in, clip);
        }
        // a dot on the newest samples
        if (m_total < 1) return;
        const int x = in + int(place(m_total - 1) - place(oldest(m_total))), radius = h < 80 ? 2 : h < 160 ? 3 : 5;
        for (int k = 0; k < k_lines; ++k) {
            const spoint16 at(int16_t(x), int16_t(in + ((255 - m_lines[k].back()) * (ih - 1) + 127) / 255));
            (void)gfx::draw::filled_ellipse(to, srect16(at, int16_t(radius)), mix(m_colors[k], white(), 90), *m_cache, clip);
        }
    }

   public:
    // lines: four of them, of k_samples
    plot(uix::graph_line* lines, gfx::draw_cache& cache, gfx::allocator& alloc) : m_lines(lines), m_cache(&cache), m_alloc(&alloc), m_memory(nullptr), m_memory_size(0), m_ring(), m_turn(0), m_total(0), m_drawn(0), m_stale(true), m_failed(false), m_mono(false) { this->touchable(false); }
    ~plot() override { release(); }
    // (it has round corners)
    bool opaque() const override { return m_mono; }
    void color(int line, color_type value) {
        if (value == m_colors[line]) return;
        m_colors[line] = value;
        m_stale = true;
        if (!m_mono) this->invalidate();
    }
    void monochrome(bool value) {
        if (value == m_mono) return;
        m_mono = value;
        release();
        this->invalidate();
    }
    void add(const int16_t (&values)[k_lines]) {
        for (int i = 0; i < k_lines; ++i) m_lines[i].push_back(values[i]);
        ++m_total;
        // so that it never overflows. It's a whole number of widths, so nothing moves
        if (m_total >= 2000000) {
            m_total -= 1000 * k_steps;
            m_drawn -= 1000 * k_steps;
        }
        this->invalidate();
    }
    void clear_data() {
        for (int i = 0; i < k_lines; ++i) m_lines[i].clear();
        m_total = m_drawn = 0;
        m_stale = true;
        this->invalidate();
    }
    size_t cache_size() const { return m_memory_size; }
};

// The screen: what's behind the sections, with the cards and their tabs
template <typename SurfaceType>
class screen_panel final : public uix::panel<SurfaceType> {
    using pixel_type = typename SurfaceType::pixel_type;
    struct card {
        srect16 bounds, tab;
        color_type color;
        card() : bounds(0, 0, -1, -1), tab(0, 0, -1, -1), color(255, 255, 255, 255) {}
    };
    card m_cards[2];
    gfx::draw_cache* m_cache;
    int m_radius;
    bool m_mono;

   protected:
    void on_paint(SurfaceType& to, const uix::paint_context& context) override {
        const srect16& clip = context.clip;
        if (m_mono) {
            (void)gfx::draw::fast_filled_rectangle(to, clip, gfx::convert<pixel_type>(black()));
            for (const card& c : m_cards)
                if (c.tab.x1 <= c.tab.x2) (void)gfx::draw::fast_filled_rectangle(to, c.tab, gfx::convert<pixel_type>(white()), clip);
            this->paint_controls(to, context);
            return;
        }
        // Nearly always it's all in the middle of a card
        bool plain = false;
        for (const card& c : m_cards) plain = plain || (clip.x1 > c.tab.x2 && clip.x2 <= c.bounds.x2 && clip.y1 >= c.bounds.y1 && clip.y2 <= c.bounds.y2 && (clip.x2 <= c.bounds.x2 - m_radius || (clip.y1 >= c.bounds.y1 + m_radius && clip.y2 <= c.bounds.y2 - m_radius)));
        (void)gfx::draw::fast_filled_rectangle(to, clip, gfx::convert<pixel_type>(plain ? card_color() : back_color()));
        for (const card& c : m_cards) {
            if (plain || !c.bounds.intersects(clip)) continue;
            (void)gfx::draw::filled_rounded_rectangle(to, c.bounds, card_color(), m_radius, *m_cache, clip);
            if (c.tab.intersects(clip)) (void)gfx::draw::filled_rounded_rectangle(to, c.bounds, c.color, m_radius, *m_cache, c.tab.crop(clip));
        }
        this->paint_controls(to, context);
    }

   public:
    explicit screen_panel(gfx::draw_cache& cache) : m_cache(&cache), m_radius(0), m_mono(false) {}
    bool opaque() const override { return true; }
    // tab: its left end, in the section's color. A monochrome one has no card, and its tab can be empty
    void place(int index, const srect16& bounds, const srect16& tab, int radius) {
        m_cards[index].bounds = bounds;
        m_cards[index].tab = tab;
        m_radius = radius;
    }
    void color(int index, color_type value) {
        if (value == m_cards[index].color) return;
        m_cards[index].color = value;
        if (!m_mono) this->invalidate(m_cards[index].tab);
    }
    void monochrome(bool value) { m_mono = value; }
};
}  // namespace espmon_ui

template <typename PixelType>
class espmon final {
   public:
    using display_type = uix::display<PixelType>;
    using pixel_type = PixelType;

   private:
    using surface_type = typename display_type::surface_type;
    using srect16 = uix::srect16;
    using color_type = espmon_ui::color_type;
    using label_type = uix::label<surface_type>;
    using bar_type = espmon_ui::bar<surface_type>;
    using graph_type = espmon_ui::plot<surface_type>;
    using screen_type = espmon_ui::screen_panel<surface_type>;
    using panel_type = uix::panel<surface_type>;
    static constexpr size_t k_hits = size_t(espmon_hit::graph) + 1;
    static constexpr size_t k_glyph_bytes = 32768;
    // the sizes of m_pixels
    static gfx::fixed24_8 small_size() { return gfx::fixed24_8(8); }
    static gfx::fixed24_8 large_size() { return gfx::fixed24_8(10); }

    struct value_entry {
        label_type label, unit;
        bar_type bar;
        char text[16], suffix[12];
        float shown;
        bool has_value;
        srect16 wide, narrow;  // the label's bounds, without the unit beside it and with it
        gfx::fixed24_8 size;   // the text's, which only gets smaller until there's a new screen
        value_entry(uix::spoint16* points, gfx::draw_cache& cache) : bar(points, cache), text(), suffix(), shown(-1), has_value(false), size() {}
    };
    struct section {
        label_type label;
        char text[12];
        value_entry value1, value2;
        section(uix::spoint16* points, gfx::draw_cache& cache) : text(), value1(points, cache), value2(points, cache) {}
    };

    gfx::const_buffer_stream m_font_stream;
    gfx::ttf_font_decoder m_decoder;
    gfx::vector_font m_font;
    // for small text on a monochrome display
    gfx::const_buffer_stream m_small_stream, m_large_stream;
    gfx::win_font_decoder m_small, m_large;
    gfx::raster_font_decoder* m_sizes[2];
    gfx::raster_font m_pixels;
    gfx::draw_cache m_cache;
    gfx::font_glyph_cache m_glyphs;
    gfx::text_layout_cache m_layouts;
    uix::spoint16 m_points[espmon_ui::k_samples];
    display_type m_display;
    // (the controls come after what they use, so they go before it)
    screen_type m_main;
    panel_type m_disconnected;
    section m_top, m_bottom;
    int16_t m_samples[4][espmon_ui::k_samples];
    uix::graph_line m_lines[4];
    graph_type m_graph;
    label_type m_message;
    srect16 m_hits[k_hits];
    uix::size16 m_size;
    int8_t m_screen_index;
    bool m_has_graph, m_is_monochrome, m_is_connected, m_is_populated;
    // Set when the next CMD_SCREEN is a new screen (after a clear, a reconnect or a change of
    // layout). Otherwise one for the current index only changes what's different.
    bool m_needs_full;

    static color_type to_color(const response_color_t& c) { return color_type(c.r, c.g, c.b, c.a); }
    static color_type white() { return espmon_ui::white(); }
    static color_type black() { return espmon_ui::black(); }
    static color_type line_color(int i) {
        static const uint8_t colors[4][3] = {{0, 128, 0}, {255, 165, 0}, {255, 255, 255}, {128, 0, 128}};
        return color_type(colors[i][0], colors[i][1], colors[i][2], 255);
    }
    value_entry& entry(int i) { return i == 0 ? m_top.value1 : i == 1 ? m_top.value2 : i == 2 ? m_bottom.value1 : m_bottom.value2; }

    // copies a label into a field that can be shorter than it. The cut's never
    // in the middle of a UTF-8 character
    static void copy_label(char* dst, size_t size, const char* src) {
        size_t n = strlen(src);
        if (n >= size) {
            n = size - 1;
            while (n > 0 && (uint8_t(src[n]) & 0xC0) == 0x80) --n;
        }
        memcpy(dst, src, n);
        dst[n] = '\0';
    }
    static void format_float(float value, char* buffer, size_t size, int decimals = 2) {
        if (isnan(value)) {
            snprintf(buffer, size, "---");
            return;
        }
        snprintf(buffer, size, "%0.*f", decimals, double(value));
        if (strchr(buffer, '.') == nullptr) return;  // (it was cut before the point)
        size_t n = strlen(buffer);
        while (n > 0 && buffer[n - 1] == '0') buffer[--n] = '\0';
        if (n > 0 && buffer[n - 1] == '.') buffer[n - 1] = '\0';
    }
    static size_t characters(const char* text) {
        size_t n = 0;
        for (; *text != '\0'; ++text) n += (uint8_t(*text) & 0xC0) != 0x80;
        return n;
    }

    // whether a small display has the room for a value's text. All of the characters are as wide
    static bool fits(const value_entry& e, const char* text, gfx::fixed24_8 size) {
        const int each = size == large_size() ? 6 : 5;
        return int(characters(text)) * each <= e.wide.width();
    }
    // Shows a value's text, at the size it was, unless it's too big for that. So the digits
    // don't change size with the number
    void show(value_entry& e) {
        if (is_compact()) {
            // the larger of the two, if it fits, and then the smaller one until there's a new screen
            e.label.text(e.text);
            if (e.size.raw == 0) e.size = large_size();
            if (!fits(e, e.text, e.size)) e.size = small_size();
            e.label.font_size(e.size);
            return;
        }
        e.label.font_size(e.size);
        e.label.text(e.text);
        if (e.size.raw != 0) {
            const srect16 b = e.label.bounds();
            const gfx::smargins16& m = e.label.margins();
            if (e.label.text_dimensions().width <= b.width() - m.x1 - m.x2) return;
            e.label.font_size(gfx::fixed24_8());
        }
        const gfx::fixed24_8 fits = e.label.actual_font_size();
        if (e.size.raw == 0 || fits < e.size) e.size = fits;
        e.label.font_size(e.size);
    }
    void format_value(value_entry& e, float value) {
        char text[sizeof(e.text)];
        // (a small display drops decimals until there's room)
        for (int decimals = 2; decimals >= 0; --decimals) {
            format_float(value, text, sizeof(text), decimals);
            if (!e.unit.visible()) {
                const size_t n = strlen(text);
                copy_label(text + n, sizeof(text) - n, e.suffix);
            }
            if (!is_compact() || fits(e, text, small_size())) break;
        }
        if (0 == strcmp(text, e.text)) return;
        memcpy(e.text, text, sizeof(text));
        show(e);
    }
    // A small monochrome display hasn't the pixels for text that goes up. So the section's label is
    // across the top of it, black on white, and units are always after the number
    bool is_compact() const { return m_is_monochrome && m_size.height / (m_has_graph ? 4 : 2) < 48; }
    // space at the edges
    int margin() const {
        if (m_is_monochrome) return m_size.width < 200 ? 0 : 2;
        return m_size.width / 80 < 3 ? 3 : m_size.width / 80;
    }
    // smooth ones, or the one made of pixels where they'd be too small for black and white
    void choose_fonts() {
        const gfx::font* const text = is_compact() ? static_cast<const gfx::font*>(&m_pixels) : &m_font;
        for (section* s : {&m_top, &m_bottom}) {
            s->label.font(*text);
            s->value1.label.font(*text);
            s->value2.label.font(*text);
        }
        for (int i = 0; i < 4; ++i) {
            entry(i).unit.font(m_is_monochrome ? static_cast<const gfx::font&>(m_pixels) : m_font);
            entry(i).unit.font_size(m_is_monochrome ? small_size() : gfx::fixed24_8());
        }
        const bool small = m_is_monochrome && m_size.width < 200;
        m_message.font(small ? static_cast<const gfx::font&>(m_pixels) : m_font);
        m_message.font_size(small ? large_size() : gfx::fixed24_8());
    }
    void place(section& s, int index, int top, int height, size_t hit) {
        const int w = m_size.width, edge = margin(), right = w - 1 - edge;
        const bool compact = is_compact();
        int x = edge, y = top, rows = height, gap = compact ? 1 : m_size.height / 56 < 2 ? 2 : m_size.height / 56;
        if (compact) {
            const int tab = height * 3 / 10 < 9 ? 9 : height * 3 / 10;
            const srect16 b = espmon_ui::rect(edge, top, right, top + tab - 1);
            m_main.place(index, b, b, 0);
            s.label.bounds(espmon_ui::rect(b.x1, b.y1, b.x2, b.y2 - 1));  // (the characters have an empty row at the top)
            m_hits[hit] = b;
            y += tab + 1;
            rows -= tab + 1;
        } else {
            const int tab = w / 11, in = m_is_monochrome ? 0 : height / 14 < 2 ? 2 : height / 14, side = m_is_monochrome ? 1 : tab / 7, ends = m_is_monochrome ? 0 : height / 12;
            const srect16 b = espmon_ui::rect(edge, top, right, top + height - 1), t = espmon_ui::rect(edge, top, edge + tab - 1, top + height - 1);
            m_main.place(index, b, m_is_monochrome ? espmon_ui::rect(0, 0, -1, -1) : t, height < 50 ? 5 : 9);
            s.label.bounds(espmon_ui::rect(t.x1 + side, t.y1 + ends, t.x2 - side, t.y2 - ends));
            m_hits[hit] = t;
            x += tab + 1;
            y += in;
            rows -= 2 * in;
        }
        const int half = (rows - gap) / 2, across = compact ? (w * 38 / 100 < 49 ? 49 : w * 38 / 100 > 80 ? 80 : w * 38 / 100) : w * 21 / 100, x2 = x + across - 1, air = half > 30 ? half / 12 : 0;
        for (int i = 0; i < 2; ++i) {
            value_entry& e = i ? s.value2 : s.value1;
            const int y1 = i ? y + rows - half : y, y2 = y1 + half - 1;
            const int third = (half + 1) / 3 - 2, unit = x2 - (third < 11 ? 11 : third) + 1;  // (smaller can't be read)
            e.wide = espmon_ui::rect(x, y1 + air, x2, y2 - air);
            e.narrow = espmon_ui::rect(x, y1 + air, unit - 2, y2 - air);
            e.unit.bounds(espmon_ui::rect(unit, y1, x2, y2));
            e.label.margins(gfx::smargins16(0, 0, int16_t(w / 160), 0));
            e.bar.bounds(espmon_ui::rect(x2 + 2 + w / 80, y1, right - (m_is_monochrome ? 0 : w / 60), y2));
            m_hits[hit + 1 + size_t(i) * 2] = espmon_ui::rect(x, y1, x2, y2);
            m_hits[hit + 2 + size_t(i) * 2] = e.bar.bounds();
        }
    }
    void place_all() {
        if (m_size.width == 0 || m_size.height == 0) return;
        const int w = m_size.width, h = m_size.height, edge = margin(), gap = h / 60 < 2 ? 2 : h / 60;
        choose_fonts();
        // the sections get a little more than half, if there's a graph
        const int bottom = m_has_graph ? h * 53 / 100 : h - edge, height = (bottom - edge - gap) / 2;
        place(m_top, 0, edge, height, size_t(espmon_hit::top_label));
        place(m_bottom, 1, edge + height + gap, height, size_t(espmon_hit::bottom_label));
        m_graph.bounds(m_has_graph ? espmon_ui::rect(edge, edge + 2 * (height + gap), w - 1 - edge, h - 1 - edge) : espmon_ui::rect(0, 0, -1, -1));  // (without one it gives back its memory)
        m_hits[size_t(espmon_hit::graph)] = m_graph.bounds();
        m_message.bounds(espmon_ui::rect(w / 8, h / 2 - w / 16, w - 1 - w / 8, h / 2 + w / 16 - 1));
        reset();
    }
    // back to a screen that's been sent nothing
    void reset() {
        m_needs_full = true;
        m_is_populated = false;
        for (int i = 0; i < 4; ++i) {
            value_entry& e = entry(i);
            const color_type c = line_color(i);
            e.suffix[0] = '\0';
            e.has_value = false;
            e.size = gfx::fixed24_8();
            e.unit.visible(false);
            e.label.bounds(e.wide);
            strcpy(e.text, "---");
            show(e);
            e.bar.value(0);
            e.bar.color(c);
            e.bar.gradient((i & 1) != 0 && !m_is_monochrome);
            e.bar.line(m_has_graph ? nullptr : &m_lines[i]);
            m_graph.color(i, c);
        }
        for (section* s : {&m_top, &m_bottom}) {
            strcpy(s->text, "---");
            s->label.text(s->text);
            section_color(*s, white());
        }
        turn_sections();
        m_graph.visible(m_has_graph);
        m_main.invalidate();
    }
    // the tab's color, and black or white on it, whichever can be read
    void section_color(section& s, color_type c) {
        m_main.color(&s == &m_bottom ? 1 : 0, c);
        const bool light = espmon_ui::red(c) * 3 + espmon_ui::green(c) * 6 + espmon_ui::blue(c) > 1100;
        s.label.color(m_is_monochrome ? (is_compact() ? black() : white()) : light ? color_type(12, 14, 18, 255) : white());
    }
    // The section labels go up or across, whichever lets both be bigger. They always go the same way
    void turn_sections() {
        if (is_compact()) {
            for (section* s : {&m_top, &m_bottom}) {
                s->label.text_orientation(uix::text_orientation::horizontal);
                s->label.font_size(s->label.bounds().height() >= 10 ? large_size() : small_size());
            }
            return;
        }
        gfx::fixed24_8 sizes[2];
        const uix::text_orientation ways[2] = {uix::text_orientation::vertical_up, uix::text_orientation::horizontal};
        for (int i = 0; i < 2; ++i) {
            for (section* s : {&m_top, &m_bottom}) {
                s->label.font_size(gfx::fixed24_8());
                s->label.text_orientation(ways[i]);
                const gfx::fixed24_8 size = s->label.actual_font_size();
                if (s == &m_top || size < sizes[i]) sizes[i] = size;
            }
        }
        // the same size, too
        const int way = sizes[0] < sizes[1] ? 1 : 0;
        for (section* s : {&m_top, &m_bottom}) {
            s->label.text_orientation(ways[way]);
            s->label.font_size(sizes[way]);
        }
    }
    // One value's unit, color, and where the unit goes. full: it's a new screen
    void set_entry(int index, bool beside, const response_screen_value_entry_t& r, bool full) {
        value_entry& e = entry(index);
        char suffix[sizeof(e.suffix)];
        char given[sizeof(r.suffix) + 1] = {};
        memcpy(given, r.suffix, sizeof(r.suffix));
        copy_label(suffix, sizeof(suffix), given);
        const bool changed = 0 != strcmp(suffix, e.suffix), moved = beside != e.unit.visible();
        memcpy(e.suffix, suffix, sizeof(suffix));
        if (full || moved) {
            e.label.bounds(beside ? e.narrow : e.wide);
            e.unit.visible(beside);
            e.size = gfx::fixed24_8();
        }
        if (full) {
            e.bar.value(0);
            e.has_value = false;
            strcpy(e.text, "---");
            show(e);
        }
        if (beside && (full || moved || changed)) e.unit.text(e.suffix);
        if (!full && e.has_value && (changed || moved)) {
            e.text[0] = '\0';
            format_value(e, e.shown);
        }
        const color_type c = to_color(r.color);
        e.bar.color(c);
        m_graph.color(index, c);
    }
    void set_section(section& s, const response_screen_entry_t& r) {
        char given[sizeof(r.label) + 1] = {}, text[sizeof(s.text)];
        memcpy(given, r.label, sizeof(r.label));
        copy_label(text, sizeof(text), given);
        section_color(s, to_color(r.color));
        if (0 == strcmp(text, s.text)) return;
        memcpy(s.text, text, sizeof(text));
        s.label.text(s.text);
    }
    void set_screen(const response_screen_t& r) {
        const bool full = m_needs_full || !m_is_populated || r.header.index != m_screen_index;
        m_screen_index = r.header.index;
        const response_screen_value_entry_t* const values[4] = {&r.top.value1, &r.top.value2, &r.bottom.value1, &r.bottom.value2};
        // Units go beside the values when any of them is longer than two characters, and
        // then all that are longer than one do
        size_t lengths[4];
        bool beside = false;
        for (int i = 0; i < 4; ++i) {
            char given[sizeof(values[i]->suffix) + 1] = {};
            memcpy(given, values[i]->suffix, sizeof(values[i]->suffix));
            lengths[i] = characters(given);
            beside = beside || (lengths[i] > 2 && !is_compact());
        }
        set_section(m_top, r.top);
        set_section(m_bottom, r.bottom);
        turn_sections();
        for (int i = 0; i < 4; ++i) {
            set_entry(i, beside && lengths[i] > 1, *values[i], full);
            entry(i).bar.gradient(!m_is_monochrome && (r.header.flags & (1 << i)) != 0);
        }
        if (full && !m_is_populated) clear_data();
        m_is_populated = true;
        m_needs_full = false;
    }
    void set_data(const response_data_t& r) {
        const response_value_t* const values[4] = {&r.top.value1, &r.top.value2, &r.bottom.value1, &r.bottom.value2};
        int16_t samples[4];
        for (int i = 0; i < 4; ++i) {
            value_entry& e = entry(i);
            float v = values[i]->scaled;
            v = isnan(v) || v < 0.f ? 0.f : v > 1.f ? 1.f : v;
            samples[i] = int16_t(v * 255);
            if (!e.has_value || roundf(values[i]->value * 1000) != roundf(e.shown * 1000)) format_value(e, values[i]->value);
            e.shown = values[i]->value;
            e.has_value = true;
            e.bar.value(v);
            if (e.bar.has_line()) e.bar.invalidate();  // its line scrolled
        }
        m_graph.add(samples);
    }

   public:
    // for the application
    void* user_ctx;

    // graph_alloc: the graph's memory, which is the most of it: PSRAM, if there is any.
    // alloc: what draws use, and what's kept between them. Internal RAM is best
    explicit espmon(gfx::allocator& graph_alloc = gfx::default_allocator(), gfx::allocator& alloc = gfx::default_allocator())
        : m_font_stream(monoxbold.handle(), size_t(monoxbold.seek(0, gfx::seek_origin::end))),  // (a position of its own: there can be several of these)
          m_decoder(m_font_stream),
          m_font(m_decoder),
          m_small_stream(fixed_5x8_data, sizeof(fixed_5x8_data)),
          m_large_stream(fixed_6x10_data, sizeof(fixed_6x10_data)),
          m_small(m_small_stream),
          m_large(m_large_stream),
          m_sizes{&m_small, &m_large},
          m_pixels(m_sizes),
          m_cache(alloc),
          m_glyphs(alloc, k_glyph_bytes),
          m_layouts(64, alloc),
          m_display(uix::size16(1, 1)),
          m_main(m_cache),
          m_top(m_points, m_cache),
          m_bottom(m_points, m_cache),
          m_lines{{m_samples[0], espmon_ui::k_samples, line_color(0)}, {m_samples[1], espmon_ui::k_samples, line_color(1)}, {m_samples[2], espmon_ui::k_samples, line_color(2)}, {m_samples[3], espmon_ui::k_samples, line_color(3)}},
          m_graph(m_lines, m_cache, graph_alloc),
          m_size(0, 0),
          m_screen_index(-1),
          m_has_graph(true),
          m_is_monochrome(false),
          m_is_connected(false),
          m_is_populated(false),
          m_needs_full(true),
          user_ctx(nullptr) {
        (void)m_decoder.initialize();
        (void)m_small.initialize();
        (void)m_large.initialize();
        m_disconnected.background(black());
        for (section* s : {&m_top, &m_bottom}) {
            s->label.font(m_font);
            m_main.controls().push_back(s->label);
            for (value_entry* e : {&s->value1, &s->value2}) {
                e->label.font(m_font);
                e->label.color(white());
                e->label.text_justify(gfx::text_justify::center_right);
                e->label.layout_cache(&m_layouts);
                e->unit.font(m_font);
                e->unit.color(white());
                e->unit.text_orientation(uix::text_orientation::vertical_up);
                e->unit.visible(false);
                m_main.controls().push_back(e->label);
                m_main.controls().push_back(e->unit);
                m_main.controls().push_back(e->bar);
            }
        }
        m_main.controls().push_back(m_graph);
        m_message.font(m_font);
        m_message.color(white());
        m_message.text("[ disconnected ]");
        m_disconnected.controls().push_back(m_message);
        m_display.draw_cache(&m_cache);
        m_display.glyph_cache(&m_glyphs);
        m_display.root(m_disconnected);
    }
    espmon(const espmon&) = delete;
    espmon& operator=(const espmon&) = delete;

    // the display, for its buffers, alignment, slice and state
    display_type& display() { return m_display; }
    const display_type& display() const { return m_display; }

    bool is_screen_populated() const { return m_is_populated; }
    int8_t screen_index() const { return m_screen_index; }
    bool has_graph() const { return m_has_graph; }
    void has_graph(bool value) {
        if (value == m_has_graph) return;
        m_has_graph = value;
        place_all();
    }
    bool is_monochrome() const { return m_is_monochrome; }
    void is_monochrome(bool value) {
        if (value == m_is_monochrome) return;
        m_is_monochrome = value;
        m_main.monochrome(value);
        m_graph.monochrome(value);
        for (int i = 0; i < 4; ++i) entry(i).bar.monochrome(value);
        place_all();
    }
    // the bytes that the graph has, or 0 if it hasn't been drawn or there weren't enough
    size_t graph_bytes() const { return m_graph.cache_size(); }
    espmon_hit hit_test(uix::spoint16 pt) const {
        for (size_t i = 0; i < k_hits - (m_has_graph ? 0 : 1); ++i)
            if (m_hits[i].intersects(pt)) return espmon_hit(i);
        return espmon_hit::none;
    }
    uix::size16 dimensions() const { return m_size; }
    // invalid_state while the panel has a buffer: refresh() until display().flushing() is false
    uix::uix_result dimensions(uix::size16 value) {
        if (value == m_size) return uix::uix_result::success;
        const uix::uix_result r = m_display.dimensions(value);
        if (r != uix::uix_result::success) return r;
        m_size = value;
        m_disconnected.bounds(srect16(m_display.bounds()));
        m_main.bounds(srect16(m_display.bounds()));
        m_glyphs.clear();
        place_all();
        return r;
    }
    // hears of touches: hit_test(e.location) says on what
    void on_event_callback(uix::control_base::on_event_callback_type callback, void* state = nullptr) {
        m_main.on_event_callback(callback, state);
        m_disconnected.on_event_callback(callback, state);
    }
    void set_flush_callback(uix::display_base::on_flush_callback_type callback, void* state = nullptr) { m_display.on_flush_callback(callback, state); }
    uix::uix_result set_transfer(uix::update_mode mode, void* buffer1, size_t size, void* buffer2 = nullptr, void* buffer3 = nullptr) { return m_display.buffers(mode, size, buffer1, buffer2, buffer3); }
    // (it can be called in an interrupt)
    GFX_FORCE_INLINE void transfer_complete() { m_display.flush_complete(); }
    void initialize() { disconnect(); }
    void disconnect() {
        m_is_connected = false;
        m_display.root(m_disconnected);
    }
    bool connected() const { return m_is_connected; }
    // Draws and sends what it can without waiting, and returns. full: false to flush once at most
    void refresh(bool full = true) { (void)m_display.update(full); }
    bool is_dirty() const { return m_display.dirty(); }
    // marks all of it to be drawn again
    void invalidate() { m_display.invalidate(); }
    void clear_data() {
        m_graph.clear_data();
        for (int i = 0; i < 4; ++i) {
            value_entry& e = entry(i);
            e.has_value = false;
            if (e.bar.has_line()) e.bar.invalidate();
        }
        // the host clears before every new screen, so the next one's new, whatever its index
        m_needs_full = true;
    }
    void accept_packet(command_t cmd, const response_t& resp, bool refresh_now = true) {
        if (!m_is_connected) {
            m_is_connected = true;
            m_is_populated = false;
            m_display.root(m_main);
        }
        switch (cmd) {
            case CMD_SCREEN: set_screen(resp.screen); break;
            case CMD_DATA: set_data(resp.data); break;
            case CMD_CLEAR: clear_data(); break;
            default: break;
        }
        if (refresh_now) refresh();
    }
};
