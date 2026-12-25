#include "abi.hpp"
#define MONOXBOLD_IMPLEMENTATION
#include <monoxbold.hpp>
#undef MONOXBOLD_IMPLEMENTATION
#include "espmon.hpp"
#include <new>
#include <string.h>
#ifdef __EMSCRIPTEN__
// Browser canvas ImageData is RGBA byte order.
using pixel_t = gfx::rgba_pixel_be<32>;
#else
// BGRA bytes, as WriteableBitmap has them
using pixel_t = gfx::argb_pixel_le<32>;
#endif
using espmon_t = espmon<pixel_t>;

// The screen is drawn in a frame of its own, and copied to the caller's buffer by Update().
// The callers set their buffer before every update, and it can be somewhere else each time. If uix
// drew in it, it would have to take it that nothing in it was any good, and draw all of the screen again.
struct instance_t {
    espmon_t app;
    uint8_t* frame = nullptr;
    size_t frame_size = 0;
    void* target = nullptr;
    size_t target_size = 0;
    ~instance_t() { delete[] frame; }
    bool resize(uint16_t width, uint16_t height) {
        if (width == 0 || height == 0) return false;
        const uix::size16 dim(width, height);
        if (frame != nullptr && dim == app.dimensions()) return true;
        const size_t size = size_t(width) * height * 4;
        uint8_t* const p = new (std::nothrow) uint8_t[size];
        if (p == nullptr) return false;
        memset(p, 0, size);
        // (a display that has buffers won't take a size that they're too small for, so the bigger one goes first)
        if (size > frame_size) {
            (void)app.set_transfer(uix::update_mode::direct, p, size);
            (void)app.dimensions(dim);
        } else {
            (void)app.dimensions(dim);
            (void)app.set_transfer(uix::update_mode::direct, p, size);
        }
        delete[] frame;
        frame = p;
        frame_size = size;
        return true;
    }
};
espmon_handle_t Create() {
    instance_t* result = new (std::nothrow) instance_t();
    if (result == nullptr) return nullptr;
    result->app.initialize();
    if (!result->resize(320, 240)) {
        delete result;
        return nullptr;
    }
    return result;
}
void Destroy(espmon_handle_t handle) {
    delete (instance_t*)handle;
}
void SetTransfer(espmon_handle_t handle, void* buffer, uint32_t bufferBytes) {
    instance_t* ths = (instance_t*)handle;
    ths->target = buffer;
    ths->target_size = bufferBytes;
}
void SetDimensions(espmon_handle_t handle, uint16_t width, uint16_t height) {
    (void)((instance_t*)handle)->resize(width, height);
}
void SetGraph(espmon_handle_t handle,uint8_t isEnabled) {
    espmon_t* ths = &((instance_t*)handle)->app;
    ths->has_graph(!!isEnabled);
}
void SetMonochrome(espmon_handle_t handle,uint8_t isEnabled) {
    espmon_t* ths = &((instance_t*)handle)->app;
    ths->is_monochrome(!!isEnabled);
}
void Update(espmon_handle_t handle, uint8_t cmd, const response_t* response, espmon_rect_t* in_dirties_buffer, uint32_t* in_out_dirties_count) {
    instance_t* ths = (instance_t*)handle;
    struct state_t {
        espmon_t* app;
        espmon_rect_t* rects;
        uint32_t capacity, count;
        bool full;
    } st = {&ths->app, in_dirties_buffer, 0, 0, false};
    if (in_dirties_buffer != nullptr && in_out_dirties_count != nullptr) st.capacity = *in_out_dirties_count;
    ths->app.set_flush_callback([](const uix::flush_info& info, void* state) {
        state_t& st = *(state_t*)state;
        if (st.capacity != 0 && !st.full) {
            if (st.count == st.capacity) {
                // out of room: one rect that covers the whole screen, and the rest are in it
                const uix::size16 dim = st.app->dimensions();
                st.rects[0] = {0, 0, dim.width, dim.height};
                st.count = 1;
                st.full = true;
            } else {
                st.rects[st.count++] = {info.bounds.x1, info.bounds.y1, info.bounds.width(), info.bounds.height()};
            }
        }
        st.app->transfer_complete();
    }, &st);
    ths->app.accept_packet((command_t)cmd, *response);
    ths->app.set_flush_callback(nullptr);  // (st is about to go)
    if (in_out_dirties_count != nullptr) *in_out_dirties_count = st.count;
    // All of it, as the caller's buffer needn't be the one from last time
    if (ths->target == nullptr || ths->target_size < ths->frame_size) return;
    if (!ths->app.is_monochrome()) {
        memcpy(ths->target, ths->frame, ths->frame_size);
        return;
    }
    // As the panel will show it: text is smooth here, and there it's only black and white
    uint8_t* const to = (uint8_t*)ths->target;
    for (size_t i = 0; i < ths->frame_size; i += 4) {
        to[i] = to[i + 1] = to[i + 2] = ths->frame[i + 1] >= 128 ? 255 : 0;
        to[i + 3] = 255;
    }
}
void HitTest(espmon_handle_t handle, int32_t x, int32_t y, int8_t* out_hit_index) {
    *out_hit_index = (int8_t)((instance_t*)handle)->app.hit_test(uix::spoint16(int16_t(x), int16_t(y)));
}

void ClearData(espmon_handle_t handle) {
    ((instance_t*)handle)->app.clear_data();
}
