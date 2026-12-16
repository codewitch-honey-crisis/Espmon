#pragma once
#include <interface.h>
#include <math.h>
#include <memory.h>
#include <stdint.h>
#include <string.h>

#include <gfx.hpp>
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

// A text label that fills its box: the font starts as big as the box is
// across, then shrinks until the text spans at most 80% of the box's length.
// Vertical (the default) reads bottom to top; horizontal reads left to right.
template <typename ControlSurfaceType>
class vvert_label : public uix::canvas_control<ControlSurfaceType> {
    using base_type = uix::canvas_control<ControlSurfaceType>;

   public:
    using type = vvert_label;
    using control_surface_type = ControlSurfaceType;

   private:
    gfx::canvas_text_info m_label_text;
    gfx::canvas_path m_label_text_path;
    gfx::rectf m_label_text_bounds;
    bool m_label_text_dirty;
    bool m_vertical;
    gfx::vector_pixel m_color;
    uix::uix_pixel m_background_color;
    // Builds the text's path at fsize and records its bounds.
    void build_path(float fsize) {
        if (m_label_text_path.initialized()) {
            m_label_text_path.clear();
        } else {
            m_label_text_path.initialize();
        }
        m_label_text_path.clear();
        m_label_text.font_size = fsize;
        m_label_text_path.text({0.f, 0.f}, m_label_text);
        m_label_text_bounds = m_label_text_path.bounds(false);
    }
    // The font size the text gets in a box this size, in either orientation.
    float fit(bool vertical) {
        const float across = vertical ? this->dimensions().width : this->dimensions().height;
        const float along = vertical ? this->dimensions().height : this->dimensions().width;
        build_path(across);
        float scale = 1.0f;
        const float tw = along * .8f;
        gfx::rectf ro = m_label_text_bounds;
        while (scale > 0.f && ((int)((ro.x2 - ro.x1 + 1.f) * scale)) >= tw) {
            scale -= 0.01;
        }
        return scale > 0.f ? across * scale : 0.f;  // 0: no size fits (nothing drawn)
    }
    void build_label_path_untransformed() {
        build_path(fit(m_vertical));
    }

   public:
    vvert_label() : base_type(), m_label_text_dirty(true), m_vertical(true) {
        m_label_text.ttf_font = &monoxbold;
        m_label_text.text_sz("Label");
        m_label_text.encoding = &gfx::text_encoding::utf8;
        m_label_text.ttf_font_face = 0;
        m_color = gfx::vector_pixel(255, 255, 255, 255);
    }
    virtual ~vvert_label() {
    }
    gfx::text_handle text() const {
        return m_label_text.text;
    }
    void text(gfx::text_handle text, size_t text_byte_count) {
        m_label_text.text = text;
        m_label_text.text_byte_count = text_byte_count;
        m_label_text_dirty = true;
        this->invalidate();
    }
    void text(const char* sz) {
        m_label_text.text_sz(sz);
        m_label_text_dirty = true;
        this->invalidate();
    }
    bool vertical() const {
        return m_vertical;
    }
    void vertical(bool value) {
        if (value == m_vertical) return;
        m_vertical = value;
        m_label_text_dirty = true;
        this->invalidate();
    }
    // The font size the current text would get in this orientation, for
    // choosing one (the label's bounds must already be set).
    float font_size_for(bool vertical) {
        m_label_text_dirty = true;  // fit() reuses the path; rebuild it before painting
        return fit(vertical);
    }
    uix::uix_pixel color() const {
        uix::uix_pixel result;
        convert(m_color, &result);
        return result;
    }
    void color(uix::uix_pixel value) {
        convert(value, &m_color);
        this->invalidate();
    }
    uix::uix_pixel background_color() const {
        return m_background_color;
    }
    void background_color(uix::uix_pixel value) {
        m_background_color = value;
        this->invalidate();
    }
    
   protected:
    virtual void on_before_paint() override {
        if (m_label_text_dirty) {
            build_label_path_untransformed();
            m_label_text_dirty = false;
        }
    }
    virtual void on_paint(control_surface_type& destination, const gfx::srect16& clip) override {
        if (m_background_color.opacity() != 0) {
            gfx::draw::filled_rectangle(destination, destination.bounds(), m_background_color);
        }
        base_type::on_paint(destination, clip);
    }
    virtual void on_paint(gfx::canvas& destination, const gfx::srect16& /*clip*/) override {
        gfx::canvas_style si = destination.style();
        si.fill_paint_type = gfx::paint_type::solid;
        si.stroke_paint_type = gfx::paint_type::none;
        si.fill_color = m_color;
        destination.style(si);
        // save the current transform
        gfx::matrix old = destination.transform();
        gfx::matrix m;
        if (m_vertical) {
            m = old.rotate(gfx::math::deg2rad(-90));
            m = m.translate(-m_label_text_bounds.width() - ((destination.dimensions().height - m_label_text_bounds.width()) * 0.5f), m_label_text_bounds.height());
        } else {
            // centered both ways
            m = old.translate(((destination.dimensions().width - m_label_text_bounds.width()) * 0.5f) - m_label_text_bounds.x1,
                              ((destination.dimensions().height - m_label_text_bounds.height()) * 0.5f) - m_label_text_bounds.y1);
        }
        destination.transform(m);
        destination.path(m_label_text_path);
        destination.render();
        destination.clear_path();
        // restore the old transform
        destination.transform(old);
    }
};

// A right-justified value readout drawn from cached glyph bitmaps. The text is
// rendered with a TrueType font whose rasterized glyphs are kept in a glyph
// cache, so repainting changing numbers mostly copies glyphs that are already
// rendered instead of filling vector outlines every time.
// Sizing: the font starts as big as the box is tall and shrinks only when a
// longer value needs it (the text spans at most 80% of the box's width), so
// the digits don't change size as the value changes. reset_fit() (a new
// screen, or new bounds) starts over at the biggest size.
template <typename ControlSurfaceType>
class value_label : public uix::control<ControlSurfaceType> {
    using base_type = uix::control<ControlSurfaceType>;

   public:
    using type = value_label;
    using control_surface_type = ControlSurfaceType;

   private:
    gfx::stream* m_stream;
    gfx::tt_font m_font;
    gfx::font_draw_cache m_draw_cache;
    gfx::font_measure_cache m_measure_cache;
    gfx::text_info m_text_info;
    gfx::rgba_pixel<32> m_color;
    float m_size;           // current font size (em); 0 = not fitted yet
    bool m_layout_dirty;    // text or size changed: work out the text origin again
    gfx::spoint16 m_origin; // where the text is drawn from, in control coordinates
    value_label(const value_label& rhs) = delete;
    value_label& operator=(const value_label& rhs) = delete;
    bool ensure_font() {
        if (m_stream == nullptr) return false;
        if (!m_font.initialized()) {
            const float sz = m_size > 0.f ? m_size : max_size();
            m_font = gfx::tt_font(*m_stream, sz, gfx::font_size_units::em);
            if (gfx::gfx_result::success != m_font.initialize()) return false;
            m_size = sz;
        }
        return true;
    }
    float max_size() const {
        const float h = (float)this->dimensions().height;
        return h > 1.f ? h : 1.f;
    }
    // shrinks the font until the current text fits; never grows it
    void fit() {
        if (!ensure_font() || m_text_info.text == nullptr || m_text_info.text_byte_count == 0) return;
        const float tw = this->dimensions().width * .8f;
        for (int tries = 0; tries < 4; ++tries) {
            gfx::size16 area;
            if (gfx::gfx_result::success != m_font.measure(uint16_t(-1), m_text_info, &area)) return;
            if (area.width <= tw || area.width == 0) return;
            float ns = m_size * (tw / area.width);
            if (ns >= m_size) ns = m_size - .5f;  // rounding: make progress
            if (ns < 1.f) ns = 1.f;
            if (ns == m_size) return;
            m_size = ns;
            m_font.size(m_size, gfx::font_size_units::em);  // the caches notice the change themselves
            m_layout_dirty = true;
        }
    }
    struct ink_state {
        int x1, y1, x2, y2;
        bool any;
    };
    static gfx::gfx_result ink_cb(gfx::spoint16 location, const gfx::const_bitmap<gfx::alpha_pixel<8>>& glyph, void* state) {
        ink_state& st = *(ink_state*)state;
        const int x2 = location.x + (int)glyph.dimensions().width - 1;
        const int y2 = location.y + (int)glyph.dimensions().height - 1;
        if (!st.any) {
            st.x1 = location.x; st.y1 = location.y; st.x2 = x2; st.y2 = y2; st.any = true;
        } else {
            if (location.x < st.x1) st.x1 = location.x;
            if (location.y < st.y1) st.y1 = location.y;
            if (x2 > st.x2) st.x2 = x2;
            if (y2 > st.y2) st.y2 = y2;
        }
        return gfx::gfx_result::success;
    }
    // Places the text like the vector label did: the ink box vertically
    // centered, the origin at width - 1.2 x the ink width.
    void layout() {
        m_layout_dirty = false;
        ink_state st = {0, 0, 0, 0, false};
        // a layout pass: the glyphs it renders land in the cache for the real draw
        m_font.draw(gfx::srect16(0, 0, 8191, 8191), m_text_info, ink_cb, &st);
        if (!st.any) {
            m_origin = gfx::spoint16(0, 0);
            return;
        }
        const int ink_w = st.x2 - st.x1 + 1, ink_h = st.y2 - st.y1 + 1;
        const int W = this->dimensions().width, H = this->dimensions().height;
        m_origin = gfx::spoint16((int16_t)lroundf(W - ink_w * 1.2f),
                                 (int16_t)((H - ink_h) / 2 - st.y1));
    }

   public:
    value_label() : base_type(), m_stream(nullptr), m_size(0.f), m_layout_dirty(true), m_origin(0, 0) {
        m_color = gfx::rgba_pixel<32>(255, 255, 255, 255);
        m_draw_cache.initialize();
        m_measure_cache.initialize();
        m_text_info.text_font = &m_font;
        m_text_info.encoding = &gfx::text_encoding::utf8;
        m_text_info.draw_cache = &m_draw_cache;
        m_text_info.measure_cache = &m_measure_cache;
        m_text_info.text_sz("");
    }
    virtual ~value_label() {
        m_draw_cache.deinitialize();
        m_measure_cache.deinitialize();
        m_font.deinitialize();
    }
    gfx::stream& font() const { return *m_stream; }
    void font(gfx::stream& value) {
        if (m_stream != &value) {
            m_stream = &value;
            m_font.deinitialize();
            m_draw_cache.clear();
            m_measure_cache.clear();
            reset_fit();
        }
    }
    // let the next text start over at the biggest size that fits
    void reset_fit() {
        if (m_size != 0.f) {
            m_size = 0.f;
            m_font.deinitialize();  // re-made at the new size on demand
        }
        m_layout_dirty = true;
        this->invalidate();
    }
    gfx::rgba_pixel<32> color() const { return m_color; }
    void color(gfx::rgba_pixel<32> value) {
        if (m_color != value) {
            m_color = value;
            this->invalidate();
        }
    }
    // kept for compatibility with the vector label; the text is right justified
    void text_justify(uix::uix_justify /*value*/) {}
    const char* text() const { return (const char*)m_text_info.text; }
    // value must stay valid while it's shown (it isn't copied)
    void text(const char* value) {
        m_text_info.text_sz(value);
        m_layout_dirty = true;
        fit();
        this->invalidate();
    }

   protected:
    virtual void on_after_resize() override {
        base_type::on_after_resize();
        reset_fit();
    }
    virtual void on_paint(control_surface_type& destination, const gfx::srect16& clip) override {
        if (m_text_info.text == nullptr || m_text_info.text_byte_count == 0) return;
        if (!m_font.initialized()) {
            if (!ensure_font()) return;
            fit();
            m_layout_dirty = true;
        }
        if (m_layout_dirty) layout();
        // wide enough that the text never wraps; the surface clips it
        const gfx::srect16 r(m_origin.x, m_origin.y, (int16_t)(m_origin.x + 4096), (int16_t)(m_origin.y + 4096));
        gfx::draw::text(destination, r, m_text_info, m_color, &clip);
    }
};

template <typename ControlSurfaceType>
class graph : public uix::control<ControlSurfaceType> {
    using base_type = uix::control<ControlSurfaceType>;

   public:
    using type = graph;
    using control_surface_type = ControlSurfaceType;
    using buffer_type = data::circular_buffer<uint8_t, 101>;
    // The lines are kept in a backing bitmap in the screen's own pixel format,
    // already drawn over the graph's (black) background, so a paint is a
    // plain row copy. It's a ring: new samples are drawn at the logical right
    // edge and m_ring_x says which physical column is logical column 0, so
    // scrolling moves an index instead of the whole bitmap.
    using lines_bitmap_type = gfx::bitmap<typename ControlSurfaceType::pixel_type>;
    typedef void* (*allocator_type)(size_t);
    typedef void  (*deallocator_type)(void*);
   private:
    struct data_line {
        uix::uix_pixel color;
        buffer_type* buffer;
        data_line* next;
    };
    gfx::mask_draw_cache* m_draw_cache;
    gfx::spoint16* m_point_buffer;
    data_line* m_first;
    lines_bitmap_type m_lines_bmp;
    int m_ring_x;
    bool m_backing_dirty;
    size_t m_new_samples;
    allocator_type m_allocator;
    deallocator_type m_deallocator;
    void clear_lines() {
        data_line* entry = m_first;
        while (entry != nullptr) {
            data_line* n = entry->next;
            delete entry;
            entry = n;
        }
        m_first = nullptr;
        if (m_lines_bmp.begin()) {
            backing_clear(m_lines_bmp.bounds());
        }
        m_backing_dirty = true;
    }
   public:
    graph(allocator_type allocator=::malloc,deallocator_type deallocator=::free) : base_type(), m_draw_cache(nullptr), m_point_buffer(nullptr), m_first(nullptr), m_ring_x(0), m_backing_dirty(true), m_new_samples(0),m_allocator(allocator),m_deallocator(deallocator) {
    }
    virtual ~graph() {
        clear_lines();
        if (m_lines_bmp.begin()) {
            m_deallocator(m_lines_bmp.begin());
        }
    }
    bool fast_path_available() const {
        return m_lines_bmp.begin()!=nullptr;   
    }
    void remove_lines() {
        clear_lines();
        this->invalidate();
    }
    bool has_lines() const {
        return m_first != nullptr;
    }
    size_t add_line(uix::uix_pixel color, buffer_type* buffer) {
        data_line* n;
        if (m_first == nullptr) {
            n = new data_line();
            if (n == nullptr) {
                return 0;  // out of memory
            }
            n->color = color;
            n->buffer = buffer;
            n->next = nullptr;
            m_first = n;
            return 1;
        }
        size_t result = 0;
        data_line* entry = m_first;
        while (entry != nullptr) {
            n = entry->next;
            if (n == nullptr) {
                n = new data_line();
                if (n == nullptr) {
                    return 0;  // out of memory
                }
                n->color = color;
                n->buffer = buffer;
                n->next = nullptr;
                entry->next = n;
                break;
            }
            entry = n;
            ++result;
        }
        m_backing_dirty = true;
        this->invalidate();
        return result + 1;
    }
    uix::uix_pixel get_line(size_t index) const {
        if (m_first == nullptr) {
            return uix::uix_pixel(0, true);
        }
        data_line* entry = m_first;
        while (entry != nullptr && index-- > 0) {
            entry = entry->next;
            if (entry == nullptr) {
                return uix::uix_pixel(0, true);
            }
        }
        return entry->color;
    }
    bool set_line(size_t index, uix::uix_pixel color) {
        if (m_first == nullptr) {
            return false;
        }
        data_line* entry = m_first;
        while (entry != nullptr && index-- > 0) {
            entry = entry->next;
            if (entry == nullptr) {
                return false;
            }
        }
        entry->color = color;
        m_backing_dirty = true;
        this->invalidate();
        return true;
    }
    bool add_data(size_t line_index, float value) {
        uint8_t v = gfx::math::clamp(0.f, value, 1.f) * 255;
        size_t i = 0;
        for (data_line* entry = m_first; entry != nullptr; entry = entry->next) {
            if (i == line_index) {
                const bool evicted = entry->buffer->size() == entry->buffer->capacity;
                if (evicted) {
                    uint8_t tmp;
                    entry->buffer->get(&tmp);
                }
                entry->buffer->put(v);
                if (line_index == 0) {
                    if (evicted) {
                        // history actually scrolled by one sample
                        if (m_new_samples < (size_t)buffer_type::capacity) ++m_new_samples;
                    } else {
                        // still filling: nothing scrolls, so the next paint does a full rebuild
                        m_backing_dirty = true;
                    }
                }
                this->invalidate();
                return true;
            }
            ++i;
        }
        return false;
    }
    void clear_data() {
        for (data_line* entry = m_first; entry != nullptr; entry = entry->next) {
            entry->buffer->clear();
        }
        m_backing_dirty = true;
        this->invalidate();
    }
    const buffer_type* buffer(size_t index) const {
        size_t i = 0;
        for (data_line* entry = m_first; entry != nullptr; entry = entry->next) {
            if (i == index) {
                return entry->buffer;
            }
            ++i;
        }
        return nullptr;
    }
    gfx::mask_draw_cache* draw_cache() {
        return m_draw_cache;
    }
    void draw_cache(gfx::mask_draw_cache* value) {
        m_draw_cache = value;
    }
    gfx::spoint16* point_buffer() {
        return m_point_buffer;
    }
    void point_buffer(gfx::spoint16* value) {
        m_point_buffer = value;
    }

   private:  // draw helpers
    int16_t line_width() const {
        return (this->dimensions().height + 29) / 30;
    }
    // round-to-nearest of span*k/10 (span, k >= 0)
    static int grid_offset(int span, int k) {
        return (span * k + 5) / 10;
    }
    // floor of j*(aw-1)/(cap-1): x offset from ax1 (non-negative)
    static int sample_x_floor(int j, int aw, int cap) {
        if (cap <= 1) return 0;
        return (j * (aw - 1)) / (cap - 1);
    }
    // ceil of j*(aw-1)/(cap-1)
    static int sample_x_ceil(int j, int aw, int cap) {
        if (cap <= 1) return 0;
        return (j * (aw - 1) + (cap - 2)) / (cap - 1);
    }
    // floor of (255-v)*(ah-1)/255: y offset from ay1 (non-negative)
    static int value_y_floor(uint8_t v, int ah) {
        return ((255 - (int)v) * (ah - 1)) / 255;
    }
    // ceil of (255-v)*(ah-1)/255
    static int value_y_ceil(uint8_t v, int ah) {
        return ((255 - (int)v) * (ah - 1) + 254) / 255;
    }
    // round-to-nearest of (255-v)*(ah-1)/255
    static int value_y_round(uint8_t v, int ah) {
        return ((255 - (int)v) * (ah - 1) + 127) / 255;
    }
    template <typename Destination>
    void render_line_smooth(Destination& destination, data_line* entry,
                            int ax1, int ay1, int ax2, int /*ay2*/,
                            int aw, int ah, int cap,
                            size_t j_start, const gfx::srect16& clip, int dx = 0) {
        const size_t n = entry->buffer->size();
        if (n < 2 || j_start >= n) return;

        const int bx2 = (int)destination.bounds().x2;
        const int by2 = (int)destination.bounds().y2;
        const bool origin = (j_start == 0);

        uint8_t pv = *entry->buffer->peek(j_start);
        int mx0 = ax1 + (origin ? sample_x_floor((int)j_start, aw, cap)
                                : sample_x_ceil((int)j_start, aw, cap));
        if (mx0 < ax1) mx0 = ax1;
        if (mx0 > ax2) mx0 = ax2;
        int my0 = ay1 + (origin ? value_y_floor(pv, ah) : value_y_ceil(pv, ah));
        m_point_buffer[0] = gfx::spoint16(gfx::math::clamp(mx0, 0, bx2),
                                          gfx::math::clamp(my0, 0, by2));
        size_t k = 1;

        for (size_t j = j_start + 1; j < n; ++j) {
            uint8_t cv = *entry->buffer->peek(j);
            int mx1 = ax1 + sample_x_ceil((int)j, aw, cap);
            if (mx1 > ax2) mx1 = ax2;
            int my1 = ay1 + value_y_ceil(cv, ah);
            const gfx::spoint16 p(gfx::math::clamp(mx1, 0, bx2),
                                  gfx::math::clamp(my1, 0, by2));
            if (p.x == m_point_buffer[k - 1].x && p.y == m_point_buffer[k - 1].y) continue;
            if (k >= 2 && m_point_buffer[k - 1].y == p.y && m_point_buffer[k - 2].y == p.y) {
                m_point_buffer[k - 1] = p;
            } else {
                m_point_buffer[k++] = p;
            }
        }
        if (k < 2) return;
        if (dx != 0) {
            // into the ring's physical columns (the clip is already physical)
            for (size_t i = 0; i < k; ++i) m_point_buffer[i].x = (int16_t)(m_point_buffer[i].x + dx);
        }
        gfx::spath16 path(k, m_point_buffer);
        gfx::draw::aa_polyline(destination, path, entry->color.opacity8(192),
                               (int16_t)line_width(),
                               gfx::line_cap::butt, gfx::line_join::bevel,
                               4, m_draw_cache, &clip);
    }
    // The backing's background: opaque black, the screen's background. (Not
    // bitmap::clear(): for a pixel format with alpha that's transparent, and
    // the backing is meant to be copied as is.)
    void backing_clear(const gfx::rect16& r) {
        m_lines_bmp.fill(r, gfx::color<typename lines_bitmap_type::pixel_type>::black);
    }
    // Clears logical columns [lx1, lx2] (full height) of the ring.
    void clear_ring_cols(int lx1, int lx2) {
        const int W = (int)m_lines_bmp.dimensions().width;
        const uint16_t y2 = m_lines_bmp.bounds().y2;
        const int p1 = (lx1 + m_ring_x) % W;
        const int p2 = (lx2 + m_ring_x) % W;
        if (p1 <= p2) {
            backing_clear(gfx::rect16((uint16_t)p1, (uint16_t)0, (uint16_t)p2, y2));
        } else {  // wraps past the physical right edge
            backing_clear(gfx::rect16((uint16_t)p1, (uint16_t)0, (uint16_t)(W - 1), y2));
            backing_clear(gfx::rect16((uint16_t)0, (uint16_t)0, (uint16_t)p2, y2));
        }
    }
    // Draws each line's samples from js onward, clipped to logical columns
    // [lx1, lx2], into the ring. A range that wraps is drawn as two pieces,
    // each with its own offset from logical to physical columns.
    void render_ring_cols(int lx1, int lx2, int ax1, int ay1, int ax2, int ay2, int aw, int ah, int cap, int S, int pad) {
        const int W = (int)m_lines_bmp.dimensions().width;
        const int16_t by2 = m_lines_bmp.bounds().y2;
        const int split = W - m_ring_x;  // first logical column that wraps to physical 0
        struct piece { int l1, l2, dx; } pieces[2];
        int np = 0;
        if (lx2 < split) {
            pieces[np++] = {lx1, lx2, m_ring_x};
        } else if (lx1 >= split) {
            pieces[np++] = {lx1, lx2, m_ring_x - W};
        } else {
            pieces[np++] = {lx1, split - 1, m_ring_x};
            pieces[np++] = {split, lx2, m_ring_x - W};
        }
        for (int i = 0; i < np; ++i) {
            const piece& pc = pieces[i];
            const gfx::srect16 sclip((int16_t)(pc.l1 + pc.dx), (int16_t)0, (int16_t)(pc.l2 + pc.dx), by2);
            for (data_line* e = m_first; e != nullptr; e = e->next) {
                const size_t n = e->buffer->size();
                if (n < 2) continue;
                // include pad + a little context so the entering join is real
                int js = (pc.l1 - pad - 2 * S - ax1) / S;
                if (js < 1) js = 1;
                if ((size_t)js > n - 1) continue;
                render_line_smooth(m_lines_bmp, e, ax1, ay1, ax2, ay2,
                                   aw, ah, cap, (size_t)js, sclip, pc.dx);
            }
        }
    }
    void update_backing(int ax1, int ay1, int ax2, int ay2, int aw, int ah) {
        // Already current? (steady state between samples, or extra repaints.)
        if (!m_backing_dirty && m_new_samples == 0) return;

        const int cap = (int)buffer_type::capacity;
        const bool smooth = (m_point_buffer != nullptr);
        const bool full_buffer = (m_first != nullptr &&
                                  m_first->buffer->size() == (size_t)cap);
        const bool integer_step = (cap > 1) && (((aw - 1) % (cap - 1)) == 0);
        const int S = (cap > 1) ? (aw - 1) / (cap - 1) : 0;
        const int pad = line_width() / 2 + 1;

        if (smooth && !m_backing_dirty && m_new_samples > 0 &&
            full_buffer && integer_step && S >= 1) {
            const int N = m_new_samples;
            const int strip_w = N * S + pad;
            if (strip_w < aw) {
                // --- incremental: rotate the ring, clear and redraw the tail strip ---
                const int W = (int)m_lines_bmp.dimensions().width;
                m_ring_x = (m_ring_x + N * S) % W;

                int strip_left = ax2 - strip_w;  // = ax2 - (N*S + pad)
                if (strip_left < ax1) strip_left = ax1;
                const int strip_right = (int)m_lines_bmp.bounds().x2;

                clear_ring_cols(strip_left, strip_right);
                render_ring_cols(strip_left, strip_right, ax1, ay1, ax2, ay2, aw, ah, cap, S, pad);
                m_new_samples = 0;
                return;
            }
            // strip too wide (paints stalled badly) -> fall through to full rebuild
        }

        // --- full rebuild: fill phase, blocky mode, non-integer width,
        //     dirty geometry, or catch-up too large ---
        m_ring_x = 0;
        backing_clear(m_lines_bmp.bounds());
        draw(m_lines_bmp, gfx::srect16((int16_t)0, (int16_t)0,
                                       m_lines_bmp.bounds().x2, m_lines_bmp.bounds().y2));
        m_new_samples = 0;
        m_backing_dirty = false;
    }
    template <typename Destination>
    void draw(Destination& destination, const gfx::srect16& clip) {
        gfx::srect16 b = (gfx::srect16)destination.bounds();
        const gfx::srect16 area(b.x1 + 1, b.y1 + 1, b.x2 - 1, b.y2 - 1);
        const int ax1 = area.x1, ay1 = area.y1, ax2 = area.x2, ay2 = area.y2;
        const int aw = ax2 - ax1 + 1;
        const int ah = ay2 - ay1 + 1;
        const int cap = (int)buffer_type::capacity;

        for (data_line* entry = m_first; entry != nullptr; entry = entry->next) {
            const size_t n = entry->buffer->size();
            if (!n) continue;

            if (m_point_buffer == nullptr) {
                if (n == 1) {
                    int yi = ay1 + value_y_round(*entry->buffer->peek(0), ah);
                    gfx::draw::filled_rectangle(destination,
                                                gfx::srect16(ax1, yi, ax1, yi), entry->color, &clip);
                    continue;
                }
                for (size_t j = 1; j < n; ++j) {
                    uint8_t pv = *entry->buffer->peek(j - 1);
                    uint8_t cv = *entry->buffer->peek(j);
                    int mx0 = ax1 + sample_x_floor((int)(j - 1), aw, cap);
                    if (mx0 < ax1) mx0 = ax1;
                    int my0 = ay1 + value_y_floor(pv, ah);
                    int mx1 = ax1 + sample_x_ceil((int)j, aw, cap);
                    if (mx1 > ax2) mx1 = ax2;
                    int my1 = ay1 + value_y_ceil(cv, ah);
                    gfx::draw::filled_rectangle(destination,
                                                gfx::srect16(mx0, my0, mx1, my1), entry->color, &clip);
                    int ox0 = mx0 + 1;
                    if (ox0 > ax2) ox0 = ax2;
                    int oy0 = my0 + 1;
                    if (oy0 > ay2) oy0 = ay2;
                    int ox1 = mx1 + 1;
                    if (ox1 > ax2) ox1 = ax2;
                    int oy1 = my1 + 1;
                    if (oy1 > ay2) oy1 = ay2;
                    gfx::draw::filled_rectangle(destination,
                                                gfx::srect16(ox0, oy0, ox1, oy1), entry->color, &clip);
                }
            } else {
                render_line_smooth(destination, entry, ax1, ay1, ax2, ay2,
                                   aw, ah, cap, /*j_start=*/0, clip);
            }
        }
    }
    static bool fast_path_ok(int aw, int cap) {
        return cap > 1 && aw > 1 && ((aw - 1) % (cap - 1) == 0) && ((aw - 1) / (cap - 1) >= 1);
    }
    
   protected:
    void on_after_resize() override {
        if (m_lines_bmp.begin()) {
            m_deallocator(m_lines_bmp.begin());
            m_lines_bmp = lines_bitmap_type();
        }
        const int aw = (int)this->dimensions().width - 2;  // inset both sides
        const int cap = (int)buffer_type::capacity;
        if (fast_path_ok(aw, cap)) {
            m_lines_bmp = gfx::create_bitmap<typename lines_bitmap_type::pixel_type>((gfx::size16)this->dimensions(),m_allocator);
            if (m_lines_bmp.begin()) backing_clear(m_lines_bmp.bounds());
        }
        // else: leave m_lines_bmp null -> on_paint takes the direct-draw path
        m_ring_x = 0;
        m_backing_dirty = true;
    }
    // Grid pixels are drawn only where the background shows, so the grid
    // stays under the lines. Runs along one row or column, within the clip.
    static void grid_run(control_surface_type& d, int x1, int y1, int x2, int y2,
                         typename control_surface_type::pixel_type grid,
                         typename control_surface_type::pixel_type bg) {
        using px_t = typename control_surface_type::pixel_type;
        constexpr const size_t bpp = px_t::bit_depth / 8;
        if (px_t::bit_depth % 8 == 0 &&
            d.span(gfx::point16((uint16_t)x1, (uint16_t)y1)).data != nullptr) {
            // straight through the surface's memory, comparing stored bytes
            uint8_t gb[bpp ? bpp : 1], bb[bpp ? bpp : 1];
            gfx::bitmap<px_t> tg(gfx::size16(1, 1), gb), tb(gfx::size16(1, 1), bb);
            tg.point(gfx::point16(0, 0), grid);
            tb.point(gfx::point16(0, 0), bg);
            for (int y = y1; y <= y2; ++y) {
                int x = x1;
                while (x <= x2) {
                    gfx::gfx_span sp = d.span(gfx::point16((uint16_t)x, (uint16_t)y));
                    size_t n = sp.data != nullptr ? sp.length / bpp : 0;
                    if (n == 0) break;
                    if (n > (size_t)(x2 - x + 1)) n = (size_t)(x2 - x + 1);
                    uint8_t* p = sp.data;
                    for (size_t i = 0; i < n; ++i, p += bpp) {
                        if (0 == memcmp(p, bb, bpp)) memcpy(p, gb, bpp);
                    }
                    x += (int)n;
                }
            }
            return;
        }
        px_t cur;
        for (int y = y1; y <= y2; ++y) {
            for (int x = x1; x <= x2; ++x) {
                const gfx::point16 pt((uint16_t)x, (uint16_t)y);
                d.point(pt, &cur);
                if (cur == bg) d.point(pt, grid);
            }
        }
    }
    // With its backing, a paint copies the backing over the whole control and
    // draws the border, so every pixel is written and the screen needn't
    // fill the background first. (The fallback without a backing draws only
    // the grid and lines, so it needs the fill.)
    bool opaque() const override {
        return m_lines_bmp.begin() != nullptr;
    }
    void on_paint(control_surface_type& destination, const gfx::srect16& clip) override {
        gfx::srect16 b = (gfx::srect16)destination.bounds();
        auto px = gfx::color<typename control_surface_type::pixel_type>::gray;

        const gfx::srect16 area(b.x1 + 1, b.y1 + 1, b.x2 - 1, b.y2 - 1);
        const int ax1 = area.x1, ay1 = area.y1, ax2 = area.x2, ay2 = area.y2;
        const int aw = ax2 - ax1 + 1;
        const int ah = ay2 - ay1 + 1;
        if (aw <= 0 || ah <= 0) {
            gfx::draw::rectangle(destination, b, px);
            return;
        }

        if (m_lines_bmp.begin() != nullptr) {
            update_backing(ax1, ay1, ax2, ay2, aw, ah);  // once per frame
            // the ring, unrolled: physical [m_ring_x, W) then [0, m_ring_x)
            const int W = (int)m_lines_bmp.dimensions().width;
            const int16_t H2 = (int16_t)m_lines_bmp.bounds().y2;
            const int first = W - m_ring_x;
            gfx::draw::bitmap(destination, gfx::srect16(0, 0, (int16_t)(first - 1), H2),
                              m_lines_bmp, gfx::rect16((uint16_t)m_ring_x, 0, (uint16_t)(W - 1), (uint16_t)H2),
                              gfx::bitmap_resize::crop, nullptr, &clip);
            if (m_ring_x > 0) {
                gfx::draw::bitmap(destination, gfx::srect16((int16_t)first, 0, (int16_t)(W - 1), H2),
                                  m_lines_bmp, gfx::rect16(0, 0, (uint16_t)(m_ring_x - 1), (uint16_t)H2),
                                  gfx::bitmap_resize::crop, nullptr, &clip);
            }
            gfx::draw::rectangle(destination, b, px, &clip);
            // the backing is drawn over opaque black (backing_clear), the screen's background
            const auto bg = gfx::color<typename control_surface_type::pixel_type>::black;
            const int cx1 = clip.x1 > ax1 ? clip.x1 : ax1, cx2 = clip.x2 < ax2 ? clip.x2 : ax2;
            const int cy1 = clip.y1 > ay1 ? clip.y1 : ay1, cy2 = clip.y2 < ay2 ? clip.y2 : ay2;
            if (cx1 <= cx2 && cy1 <= cy2) {
                for (int k = 0; k <= 10; ++k) {
                    const int x = ax1 + grid_offset(aw - 1, k);
                    if (x >= cx1 && x <= cx2) grid_run(destination, x, cy1, x, cy2, px, bg);
                }
                for (int k = 0; k <= 10; ++k) {
                    const int y = ay1 + grid_offset(ah - 1, k);
                    if (y >= cy1 && y <= cy2) grid_run(destination, cx1, y, cx2, y, px, bg);
                }
            }
            return;
        }
        // memory fallback: grid, then the lines straight onto the screen
        gfx::draw::rectangle(destination, b, px);
        for (int k = 0; k <= 10; ++k) {
            int x = ax1 + grid_offset(aw - 1, k);
            gfx::draw::line(destination, gfx::srect16(x, ay1, x, ay2), px);
        }
        for (int k = 0; k <= 10; ++k) {
            int y = ay1 + grid_offset(ah - 1, k);
            gfx::draw::line(destination, gfx::srect16(ax1, y, ax2, y), px);
        }
        draw(destination, clip);
    }
};

template <typename ControlSurfaceType>
class bar : public uix::control<ControlSurfaceType> {
    using base_type = uix::control<ControlSurfaceType>;
    using uix_color_t = gfx::color<uix::uix_pixel>;

   public:
    using type = bar;
    using control_surface_type = ControlSurfaceType;

   private:
    uix::uix_pixel m_color;
    uix::uix_pixel m_back_color;
    bool m_is_gradient;
    float m_value;
    const data::circular_buffer<uint8_t, 101>* m_buffer;
    bool m_dark_mode;
    gfx::mask_draw_cache* m_draw_cache;
    gfx::spoint16* m_point_buffer;

   public:
    bar() : base_type(), m_is_gradient(false), m_value(0), m_buffer(nullptr), m_dark_mode(true), m_draw_cache(nullptr), m_point_buffer(nullptr) {
        static constexpr const gfx::rgb_pixel<24> px(0, 255, 0);
        static constexpr const gfx::rgb_pixel<24> black(0, 0, 0);
        convert(px, &m_color);
        uix::uix_pixel px2;
        convert(black, &px2);
        m_back_color = m_color.blend(px2, .125f);
    }

    virtual ~bar() {
    }
    float value() const {
        return m_value;
    }
    void value(float value) {
        value = gfx::math::clamp(0.f, value, 1.f);
        if (value != m_value) {
            m_value = value;
            this->invalidate();
        }
    }

    void clear() {
        if (m_buffer != nullptr) {
            this->invalidate();
        }
    }

    bool is_gradient() const {
        return m_is_gradient;
    }
    void is_gradient(bool value) {
        if (value != m_is_gradient) {
            m_is_gradient = value;
            this->invalidate();
        }
    }
    bool is_dark_mode() const {
        return m_dark_mode;
    }
    void is_dark_mode(bool value) {
        if (m_dark_mode != value) {
            m_dark_mode = value;
            this->invalidate();
        }
    }
    const data::circular_buffer<uint8_t, 101>* graph_buffer() const {
        return m_buffer;
    }
    void graph_buffer(const data::circular_buffer<uint8_t, 101>* value) {
        if (m_buffer != value) {
            m_buffer = value;
            this->invalidate();
        }
    }
    uix::uix_pixel color() const {
        return m_color;
    }
    void color(uix::uix_pixel value) {
        if (value != m_color) {
            m_color = value;
            this->invalidate();
        }
    }
    uix::uix_pixel back_color() const {
        return m_back_color;
    }
    void back_color(uix::uix_pixel value) {
        if (m_back_color != value) {
            m_back_color = value;
            this->invalidate();
        }
    }
    gfx::mask_draw_cache* draw_cache() {
        return m_draw_cache;
    }
    void draw_cache(gfx::mask_draw_cache* value) {
        m_draw_cache = value;
    }
    gfx::spoint16* point_buffer() {
        return m_point_buffer;
    }
    void point_buffer(gfx::spoint16* value) {
        m_point_buffer = value;
    }

   private:  // draw helpers
    // round-to-nearest of j*(w-1)/(cap-1) - the x for sample j
    static int spark_x(int j, int w, int cap) {
        if (cap <= 1 || w <= 1) return 0;
        return (j * (w - 1) + (cap - 1) / 2) / (cap - 1);
    }
    // round-to-nearest of (255-v)*y_end/255 - the y for value v
    static int spark_y(uint8_t v, int y_end) {
        return ((255 - (int)v) * y_end + 127) / 255;
    }
    // Renders the sparkline as an antialiased polyline, clipped to the
    // horizontal window [x_from,x_to]. Where the window boundary cuts a
    // segment, an interpolated vertex is manufactured on the boundary so
    // that two adjacent windows share an identical endpoint and meet
    // without a visible gap. Uses the same point reduction as the graph.
    void render_spark(control_surface_type& destination, int x_from, int x_to, int y_end, uix::uix_pixel color, float thickness) {
        if (m_buffer == nullptr || m_point_buffer == nullptr) return;
        if (x_to <= x_from) return;
        using buffer_t = data::circular_buffer<uint8_t, 101>;
        const int cap = (int)buffer_t::capacity;
        const int w = (int)destination.dimensions().width;
        const int bx2 = (int)destination.bounds().x2;
        const int by2 = (int)destination.bounds().y2;
        const size_t n = m_buffer->size();
        if (n < 2) return;
        // the shared point buffer is sized to the data capacity
        const size_t max_points = (size_t)cap;
        size_t k = 0;  // number of points kept
        auto emit = [&](int ex, int ey) {
            const gfx::spoint16 p(gfx::math::clamp(ex, 0, bx2),
                                  gfx::math::clamp(ey, 0, by2));
            // exact duplicate (can happen when w < cap): drop it
            if (k > 0 && p.x == m_point_buffer[k - 1].x && p.y == m_point_buffer[k - 1].y) return;
            // interior of a horizontal run: extend the run rather than adding a vertex
            if (k >= 2 && m_point_buffer[k - 1].y == p.y && m_point_buffer[k - 2].y == p.y) {
                m_point_buffer[k - 1] = p;
                return;
            }
            if (k >= max_points) return;
            m_point_buffer[k++] = p;
        };
        int lx = 0, ly = 0;
        for (size_t j = 0; j < n; ++j) {
            const int x = spark_x((int)j, w, cap);
            const int y = spark_y(*m_buffer->peek(j), y_end);
            if (j > 0 && x > lx) {
                // segment enters the window: manufacture the left endpoint
                if (lx < x_from && x >= x_from) {
                    emit(x_from, ly + ((y - ly) * (x_from - lx)) / (x - lx));
                }
                // segment leaves the window: manufacture the right endpoint
                if (lx <= x_to && x > x_to) {
                    emit(x_to, ly + ((y - ly) * (x_to - lx)) / (x - lx));
                }
            }
            if (x >= x_from && x <= x_to) {
                emit(x, y);
            }
            lx = x;
            ly = y;
        }
        if (k < 2) return;
        gfx::spath16 path(k, m_point_buffer);
        // butt caps so the two halves abut at the split instead of
        // overshooting it and bleeding the wrong color past the bar edge
        gfx::draw::aa_polyline(destination, path, color, thickness,
                               gfx::line_cap::butt, gfx::line_join::round,
                               4, m_draw_cache);
    }

    // px (with its alpha) composited over bg, in the surface's format
    static typename control_surface_type::pixel_type segment_color(gfx::hsva_pixel<32> px, typename control_surface_type::pixel_type bg) {
        const uint8_t a = (uint8_t)px.template channel<gfx::channel_name::A>();
        px.template channel<gfx::channel_name::A>(255);
        typename control_surface_type::pixel_type fg;
        convert(px, &fg);
        if (a == 255) return fg;
        return fg.blend(bg, a / 255.f);
    }

   protected:
    virtual void on_paint(control_surface_type& destination, const gfx::srect16& /*clip*/) {
        typename control_surface_type::pixel_type scr_bg;
        destination.point({0, 0}, &scr_bg);
        uint16_t x_end = roundf(m_value * destination.dimensions().width - 1);
        uint16_t y_end = destination.dimensions().height - 1;
        if (m_is_gradient) {
            y_end = destination.dimensions().height * .6666;
            // two reference points for the ends of the graph
            gfx::hsva_pixel<32> px = gfx::color<gfx::hsva_pixel<32>>::red;
            gfx::hsva_pixel<32> px2 = gfx::color<gfx::hsva_pixel<32>>::green;
            auto h1 = px.channel<gfx::channel_name::H>();
            auto h2 = px2.channel<gfx::channel_name::H>();
            h2 -= 24;
            // the actual range we're drawing
            auto range = abs(h2 - h1) + 1;
            // the width of each gradient segment
            int w = (int)ceilf(destination.dimensions().width /
                               (float)range) +
                    1;
            // the step of each segment - default 1
            int s = 1;
            // if the gradient is larger than the control
            if (destination.dimensions().width < range) {
                // change the segment to width 1
                w = 1;
                // and make its step larger
                s = range / (float)destination.dimensions().width;
            }
            int x = 0;
            // c is the current color offset
            // it increases by s (step)
            int c = 0;
            // for each color in the range
            for (auto j = 0; j < range; ++j) {
                // adjust the H value (inverted and offset)
                px.channel<gfx::channel_name::H>(range - c - 1 + h1);
                // if we're drawing the filled part
                // it's fully opaque
                // otherwise it's semi-transparent
                int sw = w;
                int diff = 0;
                if (m_value == 0 || x > x_end) {
                    px.channel<gfx::channel_name::A>(95);
                    if ((x - w) <= x_end) {
                        sw = x_end - x + 1;
                        diff = w - sw;
                    }
                } else {
                    px.channel<gfx::channel_name::A>(255);
                }
                // create the rect for our segment
                gfx::srect16 r(x, y_end + 1, x + sw, destination.dimensions().height - 1);
                // the segment's color over the background, worked out once:
                // one opaque fill instead of a fill plus a per-pixel blend
                const typename control_surface_type::pixel_type seg = segment_color(px, scr_bg);
                gfx::draw::filled_rectangle(destination, r, seg);
                if (diff > 0) {
                    r = gfx::srect16(x + sw, y_end + 1, x + w, destination.dimensions().height - 1);
                    gfx::draw::filled_rectangle(destination, r, seg);
                }
                // increment
                x += w;
                c += s;
            }
        }
        if (m_value > 0) {
            // bar rectangles
            gfx::draw::filled_rectangle(destination, gfx::srect16(0, 0, x_end, y_end), m_color);
            gfx::draw::filled_rectangle(destination, gfx::srect16(x_end + 1, 0, destination.dimensions().width - 1, y_end), m_back_color);
        } else {
            gfx::draw::filled_rectangle(destination, gfx::srect16(0, 0, destination.dimensions().width - 1, y_end), m_back_color);
        }
        if (m_buffer != nullptr) {
            if (m_point_buffer == nullptr) {
                if (m_buffer->size() > 0) {
                    float x_step = (destination.dimensions().width - 1) / (float)(data::circular_buffer<uint8_t, 101>::capacity - 1);
                    float x = x_step;
                    uint8_t initial = 255 - *m_buffer->peek(0);
                    gfx::point16 opt(0, initial * (y_end) / 255);
                    size_t i = 1;
                    auto px = (m_value == 0) ? m_color : m_dark_mode ? uix_color_t::black
                                                                     : uix_color_t::white;
                    while (i < m_buffer->size()) {
                        uint8_t v = 255 - *m_buffer->peek(i);
                        gfx::point16 pt(x, v * (y_end) / 255);
                        gfx::draw::filled_rectangle(destination, gfx::rect16(opt, pt), px);
                        if (x > x_end) {
                            px = m_color;
                        }
                        opt = pt;
                        x += x_step;
                        ++i;
                    }
                }
            } else {
                // smooth lines
                if (m_buffer->size() > 1) {
                    const int w = (int)destination.dimensions().width;
                    // half as thick as the graph lines, scaled the same way,
                    // but never thinner than a pixel
                    float thickness = destination.dimensions().height / 20.0f;
                    if (thickness < 1.0f) thickness = 1.0f;
                    // where the filled part of the bar ends. -1 means there
                    // isn't one, so the whole line is drawn in the bar color.
                    // (computed signed - x_end is unsigned and wraps at 0)
                    int split = (m_value > 0.f) ? (int)lroundf(m_value * w) - 1 : -1;
                    if (split > w - 1) split = w - 1;
                    const uix::uix_pixel over_px = m_dark_mode ? uix_color_t::black : uix_color_t::white;
                    // over the filled part: inverse of the bar color
                    if (split > 0) {
                        render_spark(destination, 0, split, (int)y_end, over_px, thickness);
                    }
                    // past it: the bar color, starting on the shared vertex
                    if (split < w - 1) {
                        render_spark(destination, split < 0 ? 0 : split, w - 1, (int)y_end, m_color, thickness);
                    }
                }
            }
        }
    }
};

template <typename BitmapType, uint8_t HorizontalAlignment = 1, uint8_t VerticalAlignment = 1>
class espmon {
    using pixel_t = typename BitmapType::pixel_type;
    using palette_t = typename BitmapType::palette_type;
    using screen_t = uix::screen_ex<BitmapType, HorizontalAlignment, VerticalAlignment>;
    using control_surface_t = typename screen_t::control_surface_type;
    using color_t = gfx::color<typename BitmapType::pixel_type>;
    using uix_color_t = gfx::color<uix::uix_pixel>;
    using vcolor_t = gfx::color<gfx::vector_pixel>;
    using bar_t = bar<typename screen_t::control_surface_type>;
    using vert_label_t = vvert_label<typename screen_t::control_surface_type>;
    using label_t = value_label<typename screen_t::control_surface_type>;
    using vlabel_t = uix::vlabel<typename screen_t::control_surface_type>;
    using graph_t = graph<typename screen_t::control_surface_type>;
    using graph_buffer_t = typename graph_t::buffer_type;
    typedef void* (*allocator_type)(size_t);
    typedef void  (*deallocator_type)(void*);
    static constexpr const size_t hit_boxes_size = ((size_t)espmon_hit::graph) + 1;
    gfx::srect16 m_hit_boxes[hit_boxes_size];
    uix::display m_display;
    gfx::const_buffer_stream m_font;
    bool m_has_graph;
    bool m_is_monochrome;
    bool m_is_screen_populated;
    bool m_is_connected;
    // Set when the next CMD_SCREEN must be applied as a brand new screen
    // (after a clear, a reconnect or a layout change). Otherwise a CMD_SCREEN
    // for the current index is an in-place update: only what changed repaints.
    bool m_screen_needs_full;
    gfx::size16 m_display_size;
    screen_t m_screen;
    screen_t m_disconnected_screen;
    typedef struct {
        char value_buffer[16];
        float old_value;
        bool has_value;  // a data packet has been shown since the last clear
        char suffix_buffer[12];
        bar_t bar;
        size_t index;
        label_t label;
        vert_label_t vsuffix;
    } value_entry_t;
    typedef struct {
        char text[12];
        vert_label_t label;
        value_entry_t value1;
        value_entry_t value2;
    } screen_entry_t;
    screen_entry_t m_top;
    screen_entry_t m_bottom;
    vlabel_t m_disconnected_label;
    int8_t m_screen_index = -1;
    graph_buffer_t m_buffers[4];
    gfx::spoint16 m_points[graph_buffer_t::capacity];
    gfx::mask_draw_cache m_draw_cache;
    graph_t m_graph;
    allocator_type m_allocator;
    deallocator_type m_deallocator;
    void refresh_display(bool full = true) {
        while (m_display.dirty()) {
            m_display.update();
            if (!full) {
                break;
            }
        }
    }
    void init_disconnected_screen() {
        m_disconnected_label.bounds(gfx::srect16(0, 0, m_disconnected_screen.dimensions().width / 2, m_disconnected_screen.dimensions().width / 8).center(m_disconnected_screen.bounds()));
        uix::uix_pixel bg = uix_color_t::black;
        m_disconnected_label.font(monoxbold);
        m_disconnected_label.color(uix_color_t::white);
        m_disconnected_label.background_color(bg);
        m_disconnected_label.text("[ disconnected ]");
        m_disconnected_label.text_justify(uix::uix_justify::center);
        m_disconnected_screen.register_control(m_disconnected_label);
    }
    void init_screen() {
        m_screen_needs_full = true;
        m_top.value1.old_value = -1;
        m_top.value1.has_value = false;
        m_top.value1.suffix_buffer[0] = '\0';
        m_top.value2.old_value = -1;
        m_top.value2.has_value = false;
        m_top.value2.suffix_buffer[0] = '\0';
        m_bottom.value1.old_value = -1;
        m_bottom.value1.has_value = false;
        m_bottom.value1.suffix_buffer[0] = '\0';
        m_bottom.value2.old_value = -1;
        m_bottom.value2.has_value = false;
        m_bottom.value2.suffix_buffer[0] = '\0';
        m_top.text[0] = '\0';
        m_bottom.text[0] = '\0';
        m_screen.unregister_controls();
        int section_height_divisor = m_has_graph ? 4 : 2;
        m_screen.background_color(color_t::black);
        if (m_has_graph) {
            uix::srect16 b = m_screen.bounds();
            const auto S = (b.x2 - 2) / 100;  // integer floor
            if (S >= 1) {
                const auto W_fast = 100 * S + 3;  // nearest conforming width <= W_avail
                if(W_fast-b.width()<=(m_screen.dimensions().width/4)) {
                    const auto X1_fast = (m_screen.dimensions().width - W_fast)/2;
                    b.x1 = X1_fast;
                    b.x2 = W_fast-1+X1_fast;
                }
            }
            b.y1 = m_screen.dimensions().height / 2 + 1;
            m_graph.bounds(b);
            if(!m_graph.fast_path_available()) {
                b = m_screen.bounds();
                b.y1 = m_screen.dimensions().height / 2 + 1;
                m_graph.bounds(b);
            }
            m_graph.point_buffer(m_points);
            m_graph.draw_cache(&m_draw_cache);
            m_hit_boxes[(size_t)espmon_hit::graph] = m_graph.bounds();
            if (!m_graph.has_lines()) {
                m_graph.add_line(uix_color_t::green, &m_buffers[0]);
                m_graph.add_line(uix_color_t::orange, &m_buffers[1]);
                m_graph.add_line(uix_color_t::white, &m_buffers[2]);
                m_graph.add_line(uix_color_t::purple, &m_buffers[3]);
            }
        }
        m_top.label.bounds(gfx::srect16(0, 0, (m_screen.dimensions().width) / 10 - 1, m_screen.dimensions().height / section_height_divisor).inflate(-2, -4));
        m_hit_boxes[(size_t)espmon_hit::top_label] = m_top.label.bounds();
        m_top.label.text("---");
        m_top.label.background_color(uix_color_t::black);
        m_top.label.color(uix_color_t::white);
        m_screen.register_control(m_top.label);
        gfx::srect16 b = m_top.label.bounds();
        gfx::srect16 vb(b.x2 + 2, b.y1, b.x2 + 1 + (m_screen.dimensions().width / 5), b.height() / 2 + b.y1);
        m_top.value1.label.bounds(vb);
        m_hit_boxes[(size_t)espmon_hit::top_value1] = m_top.value1.label.bounds();
        m_top.value1.label.font(monoxbold);
        m_top.value1.label.color(uix_color_t::white);
        m_top.value1.label.text_justify(uix::uix_justify::center_right);
        strcpy(m_top.value1.value_buffer, "---");
        m_top.value1.label.text(m_top.value1.value_buffer);
        m_screen.register_control(m_top.value1.label);

        m_top.value1.vsuffix.bounds(gfx::srect16(vb.x2 - vb.height() / 3 + 2, vb.y1, vb.x2, vb.y1 + m_top.value1.label.dimensions().height - 1));
        m_top.value1.vsuffix.text("---");
        m_top.value1.vsuffix.color(m_top.value1.label.color());
        m_top.value1.vsuffix.background_color(uix_color_t::black);
        m_top.value1.vsuffix.visible(false);
        m_screen.register_control(m_top.value1.vsuffix);

        b = m_top.value1.label.bounds();
        vb = b.offset(0, b.height() + 1);
        m_top.value2.label.bounds(vb);
        m_hit_boxes[(size_t)espmon_hit::top_value2] = m_top.value2.label.bounds();
        m_top.value2.label.font(m_top.value1.label.font());
        m_top.value2.label.color(uix_color_t::white);
        m_top.value2.label.text_justify(uix::uix_justify::center_right);
        strcpy(m_top.value2.value_buffer, "---");
        m_top.value2.label.text(m_top.value2.value_buffer);
        m_screen.register_control(m_top.value2.label);

        m_top.value2.vsuffix.bounds(gfx::srect16(vb.x2 - vb.height() / 3 + 2, vb.y1, vb.x2, vb.y1 + m_top.value1.label.dimensions().height - 1));
        m_top.value2.vsuffix.text("---");
        m_top.value2.vsuffix.color(m_top.value2.label.color());
        m_top.value2.vsuffix.background_color(uix_color_t::black);
        m_top.value2.vsuffix.visible(false);
        m_screen.register_control(m_top.value2.vsuffix);

        b = m_top.value1.label.bounds();
        b.x1 = b.x2 + 4;
        b.x2 = m_screen.dimensions().width - 1;
        b.y2 -= 2;
        m_top.value1.bar.bounds(b);
        m_top.value1.bar.point_buffer(m_points);
        m_top.value1.bar.draw_cache(&m_draw_cache);
        m_hit_boxes[(size_t)espmon_hit::top_value1_bar] = m_top.value1.bar.bounds();
        m_top.value1.bar.back_color(uix_color_t::black);
        if (!m_has_graph) {
            m_top.value1.bar.point_buffer(m_points);
            m_top.value1.bar.draw_cache(&m_draw_cache);
            m_top.value1.bar.graph_buffer(&m_buffers[0]);
        }
        m_top.value1.bar.color(m_has_graph ? m_graph.get_line(0) : uix_color_t::green);
        m_screen.register_control(m_top.value1.bar);

        b = m_top.value2.label.bounds();
        b.x1 = b.x2 + 4;
        b.x2 = m_screen.dimensions().width - 1;
        b.y2 -= 2;
        m_top.value2.bar.bounds(b);
        m_hit_boxes[(size_t)espmon_hit::top_value2_bar] = m_top.value2.bar.bounds();
        auto px = uix_color_t::white;
        if (!m_has_graph) {
            m_top.value2.bar.point_buffer(m_points);
            m_top.value2.bar.draw_cache(&m_draw_cache);
            m_top.value2.bar.graph_buffer(&m_buffers[1]);
        }
        m_top.value2.bar.color(m_has_graph ? m_graph.get_line(1) : uix_color_t::orange);
        m_top.value2.bar.is_gradient(true);
        m_top.value2.bar.back_color(uix_color_t::black);
        m_screen.register_control(m_top.value2.bar);

        m_bottom.label.bounds(m_top.label.bounds().offset(0, m_screen.dimensions().height / section_height_divisor + 3));
        m_hit_boxes[(size_t)espmon_hit::bottom_label] = m_bottom.label.bounds();
        m_bottom.label.color(uix_color_t::white);
        m_bottom.label.background_color(uix_color_t::black);
        m_bottom.label.text("---");
        m_screen.register_control(m_bottom.label);
        m_bottom.value1.label.bounds(m_top.value1.label.bounds().offset(0, m_screen.dimensions().height / section_height_divisor));
        m_hit_boxes[(size_t)espmon_hit::bottom_value1] = m_bottom.value1.label.bounds();
        b = m_top.value2.label.bounds();

        vb = b.offset(0, b.height() + 1);
        m_bottom.value1.label.font(m_top.value1.label.font());
        m_bottom.value1.label.color(uix_color_t::white);
        m_bottom.value1.label.text_justify(uix::uix_justify::center_right);
        strcpy(m_bottom.value1.value_buffer, "---");
        m_bottom.value1.label.text(m_bottom.value1.value_buffer);
        m_bottom.value1.vsuffix.bounds(gfx::srect16(vb.x2 - vb.height() / 3 + 2, vb.y1, vb.x2, vb.y1 + m_top.value1.label.dimensions().height - 1));
        m_bottom.value1.vsuffix.text("---");
        m_bottom.value1.vsuffix.color(m_bottom.value1.label.color());
        m_bottom.value1.vsuffix.background_color(uix_color_t::black);
        m_bottom.value1.vsuffix.visible(false);
        m_screen.register_control(m_bottom.value1.vsuffix);

        m_screen.register_control(m_bottom.value1.label);
        b = m_bottom.value1.label.bounds();
        vb = b.offset(0, b.height() + 1);
        m_bottom.value2.label.bounds(vb);
        m_hit_boxes[(size_t)espmon_hit::bottom_value2] = m_bottom.value2.label.bounds();
        m_bottom.value2.label.color(uix_color_t::white);
        m_bottom.value2.label.text_justify(uix::uix_justify::center_right);
        m_bottom.value2.label.font(m_bottom.value1.label.font());
        strcpy(m_bottom.value2.value_buffer, "---");
        m_bottom.value2.label.text(m_bottom.value2.value_buffer);
        m_screen.register_control(m_bottom.value2.label);
        m_bottom.value2.vsuffix.bounds(gfx::srect16(vb.x2 - vb.height() / 3 + 2, vb.y1, vb.x2, vb.y1 + m_top.value1.label.dimensions().height - 1));
        m_bottom.value2.vsuffix.text("---");
        m_bottom.value2.vsuffix.color(m_bottom.value2.label.color());
        m_bottom.value2.vsuffix.background_color(uix_color_t::black);
        m_bottom.value2.vsuffix.visible(false);
        m_screen.register_control(m_bottom.value2.vsuffix);

        b = m_bottom.value1.label.bounds();
        b.x1 = b.x2 + 4;
        b.x2 = m_screen.dimensions().width - 1;
        b.y2 -= 2;
        m_bottom.value1.bar.bounds(b);

        m_hit_boxes[(size_t)espmon_hit::bottom_value1_bar] = m_bottom.value1.bar.bounds();
        if (!m_has_graph) {
            m_bottom.value1.bar.graph_buffer(&m_buffers[2]);
            m_bottom.value1.bar.point_buffer(m_points);
            m_bottom.value1.bar.draw_cache(&m_draw_cache);
        }
        m_bottom.value1.bar.color(m_has_graph ? m_graph.get_line(2) : uix_color_t::white);
        m_bottom.value1.bar.back_color(uix_color_t::black);
        m_screen.register_control(m_bottom.value1.bar);

        b = m_bottom.value2.label.bounds();
        b.x1 = b.x2 + 4;
        b.x2 = m_screen.dimensions().width - 1;
        b.y2 -= 2;
        m_bottom.value2.bar.bounds(b);
        bar_t bb;

        if (!m_has_graph) {
            m_bottom.value2.bar.graph_buffer(&m_buffers[3]);
            m_bottom.value2.bar.point_buffer(m_points);
            m_bottom.value2.bar.draw_cache(&m_draw_cache);
        }

        m_hit_boxes[(size_t)espmon_hit::bottom_value2_bar] = m_bottom.value2.bar.bounds();
        px = uix_color_t::white;
        m_bottom.value2.bar.back_color(uix_color_t::black);
        if (!m_has_graph) {
        }
        m_bottom.value2.bar.color(m_has_graph ? m_graph.get_line(3) : uix_color_t::purple);
        m_bottom.value2.bar.is_gradient(true);
        m_screen.register_control(m_bottom.value2.bar);

        if (m_has_graph) {
            m_screen.register_control(m_graph);
        }
        m_display.active_screen(m_screen);
        m_is_screen_populated = false;
    }

    static uix::uix_pixel to_color(const response_color_t& col) {
        return uix::uix_pixel(col.r, col.g, col.b, col.a);
    }
    // copies a label into a field that can be shorter than the label. when it
    // doesn't fit, the cut is moved back to the end of the last whole UTF-8
    // character so a partial multibyte sequence never ends up on screen.
    static void copy_label(char* dst, size_t dst_size, const char* src) {
        if (dst == nullptr || dst_size == 0) {
            return;
        }
        const int n = snprintf(dst, dst_size, "%s", src);
        if (n < 0 || (size_t)n < dst_size) {
            return;
        }
        size_t end = dst_size - 1;  // bytes kept
        size_t cont = 0;            // continuation bytes at the end
        while (cont < end && (((uint8_t)dst[end - 1 - cont]) & 0xC0) == 0x80) {
            ++cont;
        }
        if (cont < end) {
            const uint8_t lead = (uint8_t)dst[end - 1 - cont];
            const size_t need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
            if (need != cont + 1) {
                end -= cont + 1;
            }
        }
        dst[end] = '\0';
    }
    static void format_float(float expr, char* buffer, size_t size) {
        if (buffer == nullptr || size == 0) {
            return;
        }
        memset(buffer, 0, size);
        if (isnan(expr)) {
            // up to three dashes, leaving room for the terminator
            const size_t dashes = size - 1 < 3 ? size - 1 : 3;
            for (size_t i = 0; i < dashes; ++i) {
                buffer[i] = '-';
            }
            return;
        }
        snprintf(buffer, size, "%0.2f", expr);
        const size_t len = strlen(buffer);
        // only trim when the decimal point made it into the buffer, or a
        // truncated large number like "1000000" would lose its zeros
        if (len == 0 || strchr(buffer, '.') == nullptr) {
            return;
        }
        for (size_t i = len - 1; i > 0; --i) {
            char ch = buffer[i];
            if (ch == '0' || ch == '.') {
                buffer[i] = '\0';
                if (ch == '.') {
                    break;
                }
            } else if (ch != '\0') {
                break;
            }
        }
    }
    size_t utf8_len(const char* text) {
        int32_t cp;
        const uint8_t* data = (const uint8_t*)text;
        size_t result = 0;
        while (*data) {
            size_t l = 3;  // max num chars per codepoint
            if (::gfx::gfx_result::success != gfx::text_encoding::utf8.to_utf32((::gfx::text_handle)data, &cp, &l)) {
                return result;
            }
            data += l;
            ++result;
        }
        return result;
    }
    // Writes the value label's text: the number, plus the unit when the unit
    // is shown inline (horizontal) rather than in the vertical suffix label.
    // Only touches the label (so only repaints it) when the text it shows
    // actually changes.
    void format_value_label(value_entry_t& entry, float value) {
        char buf[sizeof(entry.value_buffer)];
        format_float(value, buf, sizeof(buf));
        if (!entry.vsuffix.visible()) {
            size_t len = strlen(buf);
            strncpy(buf + len, entry.suffix_buffer, sizeof(buf) - len - 1);
            buf[sizeof(buf) - 1] = '\0';
        }
        if (0 != strcmp(buf, entry.value_buffer) || entry.label.text() != entry.value_buffer) {
            memcpy(entry.value_buffer, buf, sizeof(buf));
            entry.label.text(entry.value_buffer);
        }
    }
    // Applies one value's unit, color and unit placement.
    // full: a brand new screen; resets the value and lays everything out.
    // !full: an in-place update (e.g. alt() switched sources and the unit
    //   changed); only controls whose state actually changes are touched, so
    //   only they invalidate and repaint.
    void set_screen_value_entry(value_entry_t& entry, size_t index, bool vert, const response_screen_value_entry_t& rentry, bool full) {
        const bool suffix_changed = 0 != strncmp(entry.suffix_buffer, rentry.suffix, sizeof(entry.suffix_buffer) - 1);
        const bool vert_changed = vert != entry.vsuffix.visible();
        entry.index = index;
        if (suffix_changed) {
            strncpy(entry.suffix_buffer, rentry.suffix, sizeof(entry.suffix_buffer) - 1);
            entry.suffix_buffer[sizeof(entry.suffix_buffer) - 1] = '\0';
        }
        if (full) {
            entry.bar.value(0);
            entry.label.reset_fit();  // a new screen: start over at the biggest size
            entry.label.text("---");
            entry.has_value = false;  // so the next data packet rewrites the label
        }
        if (full || vert_changed) {
            gfx::srect16 b = entry.label.bounds();
            gfx::srect16 bv = entry.vsuffix.bounds();
            if (vert) {
                entry.label.bounds(gfx::srect16(b.x1, b.y1, bv.x1 - 2, b.y2));
                entry.vsuffix.visible(true);
            } else {
                entry.label.bounds(gfx::srect16(b.x1, b.y1, bv.x2 - 2, b.y2));
                entry.vsuffix.text("");
                entry.vsuffix.visible(false);
            }
        }
        if (vert && (full || vert_changed || suffix_changed)) {
            entry.vsuffix.text(entry.suffix_buffer);
        }
        if (!full && entry.has_value && (suffix_changed || vert_changed)) {
            // the inline unit (or its absence) is part of the value text
            format_value_label(entry, entry.old_value);
        }
        auto col = to_color(rentry.color);
        entry.bar.color(col);  // bar setters only invalidate on change
        if (m_has_graph && (full || m_graph.get_line(entry.index) != col)) {
            m_graph.set_line(entry.index, col);
        }
        if (!m_is_monochrome) {
            entry.bar.back_color(col.blend(uix_color_t::black, .25));
        } else {
            entry.bar.back_color(uix_color_t::black);
        }
    }
    // Applies one value from a data packet.
    void set_value_entry_data(value_entry_t& entry, size_t index, const response_value_t& data) {
        float v = data.scaled;
        if (isnan(v)) {
            v = 0.f;
        }
        if (m_has_graph) {
            m_graph.add_data(index, v);
        }
        if (!entry.has_value || roundf(data.value * 1000) != roundf(entry.old_value * 1000)) {
            format_value_label(entry, data.value);
        }
        entry.old_value = data.value;
        entry.has_value = true;
        entry.bar.value(v);  // repaints only if the value changed
        if (!m_has_graph) {
            entry.bar.invalidate();  // its sparkline scrolled
        }
    }
    void set_gradients(uint8_t flags) {
        m_top.value1.bar.is_gradient((flags & (1 << 0)));
        m_top.value2.bar.is_gradient((flags & (1 << 1)));
        m_bottom.value1.bar.is_gradient((flags & (1 << 2)));
        m_bottom.value2.bar.is_gradient((flags & (1 << 3)));
    }
    void set_screen_entry(screen_entry_t& entry, const response_screen_entry_t& rentry) {
        if (0 != strcmp(entry.text, rentry.label)) {
            copy_label(entry.text, sizeof(entry.text), rentry.label);
            entry.label.text(entry.text);
        }
        uix::uix_pixel col = to_color(rentry.color);
        if (col != entry.label.color()) {
            entry.label.color(col);
        }
    }

   public:
    espmon(allocator_type allocator = ::malloc,deallocator_type deallocator = ::free) : m_graph(allocator,deallocator) {
        m_has_graph = true;
        m_is_monochrome = false;
        m_is_screen_populated = false;
        m_is_connected = false;
        m_screen_needs_full = true;
        // No size yet, so the first dimensions() call always lays the screen out.
        // (gfx::size16's constructor leaves it uninitialized: with whatever a
        // previous espmon left in this memory, a same-sized dimensions() call
        // would be skipped and the screen never sized, drawing black.)
        m_display_size = gfx::size16(0, 0);
        m_screen_index = -1;
        m_allocator = allocator;
        m_deallocator = deallocator;
    }
    // application defined use
    void* user_ctx;
    bool is_screen_populated() const {
        return m_is_screen_populated;
    }
    int8_t screen_index() const {
        return m_screen_index;
    }
    bool has_graph() const {
        return m_has_graph;
    }
    void has_graph(bool value) {
        if (m_has_graph != value) {
            m_has_graph = value;
            init_screen();
            m_is_screen_populated = false;
            m_screen.validate_all();
            m_screen.invalidate();
        }
    }
    bool is_monochrome() const {
        return m_is_monochrome;
    }
    void is_monochrome(bool value) {
        if (m_is_monochrome != value) {
            m_is_monochrome = value;
            m_is_screen_populated = false;
            m_screen.validate_all();
            m_screen.invalidate();
        }
    }
    espmon_hit hit_test(gfx::spoint16 pt) {
        for (size_t i = 0; i < hit_boxes_size - (!has_graph()); ++i) {
            if (m_hit_boxes[i].intersects(pt)) {
                return (espmon_hit)i;
            }
        }
        return espmon_hit::none;
    }
    void dimensions(gfx::size16 dimensions) {
        if (dimensions != m_display_size) {
            m_draw_cache.release();
            m_screen.unregister_controls();
            m_screen.dimensions((gfx::ssize16)dimensions);
            m_draw_cache.ensure((size_t)dimensions.width);
            m_display_size = dimensions;
            init_screen();
            m_is_screen_populated = false;
            m_screen.update_strategy(uix::screen_update_strategy::balanced);
            m_screen.validate_all();
            m_screen.invalidate();

            m_disconnected_screen.unregister_controls();
            m_disconnected_screen.dimensions((gfx::ssize16)dimensions);
            init_disconnected_screen();
            m_disconnected_screen.validate_all();
            m_disconnected_screen.invalidate();
        }
    }
    uix::size16 dimensions() const {
        return m_display_size;
    }
    void transfer_complete() { m_display.flush_complete(); }
    void disconnect() {
        m_is_connected = false;
        m_display.active_screen(m_disconnected_screen);
    }
    bool connected() const {
        return m_is_connected;
    }
    void refresh(bool full = true) {
        refresh_display(full);
    }
    bool is_dirty() const {
        return m_display.dirty();
    }
    void clear_data() {
        m_graph.clear_data();
        m_top.value1.old_value = -1;
        m_top.value1.has_value = false;
        m_top.value1.bar.clear();
        m_top.value2.old_value = -1;
        m_top.value2.has_value = false;
        m_top.value2.bar.clear();
        m_bottom.value1.old_value = -1;
        m_bottom.value1.has_value = false;
        m_bottom.value1.bar.clear();
        m_bottom.value2.old_value = -1;
        m_bottom.value2.has_value = false;
        m_bottom.value2.bar.clear();
        // The host clears before every new screen, so the next CMD_SCREEN is
        // a new screen even if its index matches the current one.
        m_screen_needs_full = true;
    }
    void accept_packet(command_t cmd, const response_t& resp, bool refresh = true) {
        if (!m_is_connected) {
            m_display.active_screen(m_screen);
            m_is_connected = true;
            if (refresh) {
                refresh_display();
            }
            m_is_screen_populated = false;
        }
        if (cmd == CMD_SCREEN) {
            const response_screen_t& scr = resp.screen;
            // A CMD_SCREEN for the screen already showing, with no clear in
            // between, is an update (the host resends it when a value's unit
            // changes, e.g. when alt() switches sources). Apply it in place so
            // only the affected controls repaint and the bars/graph keep their data.
            const bool full = m_screen_needs_full || !m_is_screen_populated || scr.header.index != m_screen_index;
            m_screen_index = scr.header.index;
            uint8_t flags = scr.header.flags;
            if (m_is_monochrome) {
                flags &= 0xF0;  // turn off gradients for monochrome displays
            }

            // Units are shown vertically beside the value when any unit is
            // longer than vlen characters; then every unit longer than one
            // character goes vertical. One unit changing can flip them all.
            static const size_t vlen = 2;
            bool is_vert;
            size_t vert[] = {
                utf8_len(scr.top.value1.suffix),
                utf8_len(scr.top.value2.suffix),
                utf8_len(scr.bottom.value1.suffix),
                utf8_len(scr.bottom.value2.suffix)};
            is_vert = (vert[0] > vlen) || (vert[1] > vlen) || (vert[2] > vlen) || (vert[3] > vlen);

            set_screen_entry(m_top, scr.top);
            set_screen_value_entry(m_top.value1, 0, is_vert && (vert[0] > 1), scr.top.value1, full);
            set_screen_value_entry(m_top.value2, 1, is_vert && (vert[1] > 1), scr.top.value2, full);

            set_screen_entry(m_bottom, scr.bottom);
            // The section labels read vertically or horizontally, whichever lets
            // both be bigger with the text they have now (a wide layout favors
            // horizontal); like the units, both always go the same way.
            {
                const float tv = m_top.label.font_size_for(true), bv = m_bottom.label.font_size_for(true);
                const float th = m_top.label.font_size_for(false), bh = m_bottom.label.font_size_for(false);
                const bool horizontal = (th < bh ? th : bh) > (tv < bv ? tv : bv);
                m_top.label.vertical(!horizontal);
                m_bottom.label.vertical(!horizontal);
            }
            set_screen_value_entry(m_bottom.value1, 2, is_vert && (vert[2] > 1), scr.bottom.value1, full);
            set_screen_value_entry(m_bottom.value2, 3, is_vert && (vert[3] > 1), scr.bottom.value2, full);

            set_gradients(flags);
            if (full) {
                if (!m_is_screen_populated) {
                    clear_data();
                }
                m_is_screen_populated = true;
                m_screen.validate_all();
                m_screen.invalidate();
            }
            m_screen_needs_full = false;
            if (refresh) {
                refresh_display();
            }
        }
        if (cmd == CMD_DATA) {  // screen data
            const response_data_t& data = resp.data;
            set_value_entry_data(m_top.value1, 0, data.top.value1);
            set_value_entry_data(m_top.value2, 1, data.top.value2);
            set_value_entry_data(m_bottom.value1, 2, data.bottom.value1);
            set_value_entry_data(m_bottom.value2, 3, data.bottom.value2);
            if (refresh) {
                refresh_display();
            }
        }
        if (cmd == CMD_CLEAR) {
            clear_data();
            if (refresh) {
                refresh_display();
            }
        }
    }
    void set_flush_callback(uix::screen_base::on_flush_callback_type flush_callback, void* flush_state = nullptr) {
        m_display.on_flush_callback(flush_callback, flush_state);
        m_display.active_screen(m_screen);
    }
    void set_transfer(uix::screen_update_mode update_mode, uint8_t* buffer1, size_t buffer_size, uint8_t* buffer2 = nullptr) {
        m_display.update_mode(update_mode);
        m_display.buffer_size(buffer_size);
        m_display.buffer1(buffer1);
        m_display.buffer2(buffer2);
        if (m_is_connected) {
            m_display.active_screen(m_screen);
        } else {
            m_display.active_screen(m_disconnected_screen);
        }
    }
    void initialize() {
        init_screen();
        init_disconnected_screen();
        m_is_connected = false;
        m_display.active_screen(m_disconnected_screen);
    }
};