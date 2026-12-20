// A C interface over litehtml for the Rust core (render/lite.rs).
//
// The container forwards every drawing and font call to Rust through a table of function pointers. No C++ exception
// leaves this file: each extern "C" function catches all of them and reports failure.
//
// draw_text gets two more values than litehtml gives: the index of the text element in document order, and the index
// of its nearest non-inline ancestor. Selection and copy use them for reading order and for the line breaks between
// blocks. They come from a map of the text elements, made before each draw. The vendored el_text has a small patch
// for it: draw() names its element to the container (begin_text_element) around its draw_text calls.
//
// litehtml passes each drawing call the chain of clip regions that applies to it. The Rust side keeps a clip stack
// instead, so the container pops and pushes clips to match the chain before each call, and pops them all after the
// draw. Images are ids for litehtml; the container keeps their URLs.
//
// Layout has a time budget: past it, check_layout_budget throws (the patched render_item::render calls it at every box
// layout), lh_render returns 0, and the Rust side shows the mail as plain text. Nested tables and shrink-to-fit boxes
// lay out their content more than once per level, so hostile mail could run for ever.

#include <litehtml.h>
#include <litehtml/el_text.h>
#include <litehtml/render_item.h>
#include <litehtml/master_css.h>

#include <chrono>
#include <cstdint>
#include <limits>
#include <string>
#include <vector>
#include <unordered_map>

extern "C" {

struct lh_rect
{
    float x, y, width, height;
};

struct lh_color
{
    uint8_t r, g, b, a;
};

struct lh_radii
{
    float top_left_x, top_left_y, top_right_x, top_right_y;
    float bottom_right_x, bottom_right_y, bottom_left_x, bottom_left_y;
};

struct lh_layer
{
    lh_rect border_box;
    lh_radii radius;
    lh_rect clip_box;
    lh_rect origin_box;
    int32_t repeat;
    int32_t is_root;
    // The text color of the element that paints the layer.
    lh_color text_color;
};

struct lh_border
{
    float width;
    int32_t style;
    lh_color color;
};

struct lh_borders
{
    lh_border left, top, right, bottom;
    lh_radii radius;
};

struct lh_font_desc
{
    const char* family;
    float size;
    int32_t italic;
    int32_t weight;
    int32_t decoration;
    float decoration_thickness;
    int32_t decoration_current_color;
    lh_color decoration_color;
    // Extra advance after each character in CSS px (letter-spacing).
    float letter_spacing;
};

struct lh_metrics
{
    float font_size, height, ascent, descent, x_height, ch_width;
};

struct lh_stop
{
    float offset;
    lh_color color;
};

struct lh_callbacks
{
    uintptr_t (*create_font)(void* ctx, const lh_font_desc* desc, lh_metrics* metrics);
    float (*text_width)(void* ctx, const char* text, uintptr_t font);
    void (*draw_text)(void* ctx, const char* text, uintptr_t font, lh_color color, lh_rect pos, int32_t text_index,
                      int32_t block_index);
    void (*draw_marker)(void* ctx, int32_t kind, lh_color color, lh_rect pos);
    void (*load_image)(void* ctx, const char* src);
    void (*image_size)(void* ctx, const char* src, float* width, float* height);
    void (*draw_image)(void* ctx, const lh_layer* layer, const char* url);
    void (*fill)(void* ctx, const lh_layer* layer, lh_color color);
    // kind 0 is linear (x0, y0 to x1, y1), kind 1 is radial (center x0, y0 and radii x1, y1).
    void (*gradient)(void* ctx, const lh_layer* layer, int32_t kind, float x0, float y0, float x1, float y1,
                     const lh_stop* stops, size_t count);
    void (*borders)(void* ctx, const lh_borders* borders, lh_rect pos);
    void (*push_clip)(void* ctx, lh_rect pos, const lh_radii* radius);
    void (*pop_clip)(void* ctx);
    void (*transform_text)(void* ctx, void* out, const char* text, int32_t mode);
};

}  // extern "C"

namespace
{
    lh_rect rect(const litehtml::position& p)
    {
        return {p.x, p.y, p.width, p.height};
    }

    lh_color color(const litehtml::web_color& c)
    {
        return {c.red, c.green, c.blue, c.alpha};
    }

    lh_radii radii(const litehtml::border_radiuses& r)
    {
        return {r.top_left_x,     r.top_left_y,     r.top_right_x,   r.top_right_y,
                r.bottom_right_x, r.bottom_right_y, r.bottom_left_x, r.bottom_left_y};
    }

    lh_layer layer(const litehtml::background_layer& l)
    {
        return {rect(l.border_box), radii(l.border_radius), rect(l.clip_box), rect(l.origin_box),
                static_cast<int32_t>(l.repeat), l.is_root ? 1 : 0, color(l.text_color)};
    }

    lh_border border(const litehtml::border& b)
    {
        return {b.width, static_cast<int32_t>(b.style), color(b.color)};
    }

    // Thrown when a layout runs past its time budget.
    struct out_of_time
    {
    };

    // The deepest element tree that the shim lays out. html5ever already checked the mail, but gumbo parses it again
    // and could nest deeper; layout and draw recurse per level.
    constexpr size_t max_depth = 160;

    struct text_info
    {
        int32_t text_index;
        int32_t block_index;
    };

    class container final : public litehtml::document_container
    {
    public:
        container(const lh_callbacks* cb, void* ctx) : m_cb(*cb), m_ctx(ctx) {}

        float width = 0;
        float height = 0;
        std::unordered_map<const litehtml::element*, text_info> texts;
        // The end of the time budget of the current layout, and a count of calls between clock reads.
        std::chrono::steady_clock::time_point deadline = std::chrono::steady_clock::time_point::max();
        uint32_t work = 0;

        litehtml::uint_ptr create_font(const litehtml::font_description& d, const litehtml::document*,
                                       litehtml::font_metrics* fm) override
        {
            lh_font_desc desc{d.family.c_str(),
                              d.size.value(),
                              d.style == litehtml::font_style_italic ? 1 : 0,
                              d.weight,
                              d.decoration_line,
                              d.decoration_thickness.is_predefined() ? 0.0f : d.decoration_thickness.val(),
                              d.decoration_color == litehtml::web_color::current_color ? 1 : 0,
                              color(d.decoration_color),
                              d.letter_spacing.value()};
            lh_metrics m{};
            auto font = m_cb.create_font(m_ctx, &desc, &m);
            if (fm)
            {
                fm->font_size = m.font_size;
                fm->height = m.height;
                fm->ascent = m.ascent;
                fm->descent = m.descent;
                fm->x_height = m.x_height;
                fm->ch_width = m.ch_width;
                fm->draw_spaces = true;
                fm->sub_shift = m.font_size / 5;
                fm->super_shift = m.font_size / 3;
            }
            return font;
        }

        // Fonts live as long as the Rust document.
        void delete_font(litehtml::uint_ptr) override {}

        litehtml::pixel_t text_width(const char* text, litehtml::uint_ptr font) override
        {
            check_layout_budget();
            return m_cb.text_width(m_ctx, text, font);
        }

        // Called by the patched render_item::render at every box layout, second passes of tables, inline blocks,
        // floats and positioned boxes included, and by text_width. Reads the clock every 256 calls.
        void check_layout_budget() override
        {
            if ((++work & 255) == 0 && std::chrono::steady_clock::now() > deadline)
            {
                throw out_of_time{};
            }
        }

        void begin_text_element(const litehtml::element* el) override
        {
            m_text_el = el;
        }

        void draw_text(litehtml::uint_ptr, const char* text, const litehtml::draw_text_opt& opt) override
        {
            apply_clip(opt.clip);
            auto found = m_text_el ? texts.find(m_text_el) : texts.end();
            text_info info = found == texts.end() ? text_info{-1, -1} : found->second;
            m_cb.draw_text(m_ctx, text, opt.font, color(opt.color), rect(opt.pos), info.text_index, info.block_index);
        }

        litehtml::pixel_t pt_to_px(float pt) const override
        {
            return pt * 96.0f / 72.0f;
        }

        litehtml::pixel_t get_default_font_size() const override
        {
            return 16;
        }

        const char* get_default_font_name() const override
        {
            return "Segoe UI";
        }

        void draw_list_marker(litehtml::uint_ptr, const litehtml::list_marker& marker,
                              const litehtml::clipping* clip) override
        {
            apply_clip(clip);
            if (marker.image_id)
            {
                litehtml::background_layer l;
                l.border_box = l.clip_box = l.origin_box = marker.pos;
                l.repeat = litehtml::background_repeat_no_repeat;
                lh_layer out = layer(l);
                if (const char* url = image_url(*marker.image_id))
                {
                    m_cb.draw_image(m_ctx, &out, url);
                }
                return;
            }
            m_cb.draw_marker(m_ctx, static_cast<int32_t>(marker.marker_type), color(marker.color), rect(marker.pos));
        }

        // The id of an image is its index in m_images plus one; the same URL keeps its id.
        litehtml::uint_ptr load_image(const std::string& src, const std::string&, bool) override
        {
            auto found = m_image_ids.find(src);
            if (found != m_image_ids.end())
            {
                return found->second;
            }
            m_images.push_back(src);
            litehtml::uint_ptr id = m_images.size();
            m_image_ids.emplace(src, id);
            m_cb.load_image(m_ctx, src.c_str());
            return id;
        }

        void get_image_size(litehtml::uint_ptr id, litehtml::size& sz) override
        {
            float w = 0, h = 0;
            if (const char* url = image_url(id))
            {
                m_cb.image_size(m_ctx, url, &w, &h);
            }
            sz.width = w;
            sz.height = h;
        }

        void draw_image(litehtml::uint_ptr, const litehtml::background_layer& l, litehtml::uint_ptr id,
                        const litehtml::clipping* clip) override
        {
            const char* url = image_url(id);
            if (!url)
            {
                return;
            }
            apply_clip(clip);
            lh_layer out = layer(l);
            m_cb.draw_image(m_ctx, &out, url);
        }

        void draw_solid_fill(litehtml::uint_ptr, const litehtml::background_layer& l, const litehtml::web_color& c,
                             const litehtml::clipping* clip) override
        {
            apply_clip(clip);
            lh_layer out = layer(l);
            m_cb.fill(m_ctx, &out, color(c));
        }

        void draw_linear_gradient(litehtml::uint_ptr, const litehtml::background_layer& l,
                                  const litehtml::background_layer::linear_gradient& g,
                                  const litehtml::clipping* clip) override
        {
            apply_clip(clip);
            gradient(l, 0, g.start.x, g.start.y, g.end.x, g.end.y, g.color_points);
        }

        void draw_radial_gradient(litehtml::uint_ptr, const litehtml::background_layer& l,
                                  const litehtml::background_layer::radial_gradient& g,
                                  const litehtml::clipping* clip) override
        {
            apply_clip(clip);
            gradient(l, 1, g.position.x, g.position.y, g.radius.x, g.radius.y, g.color_points);
        }

        // ponytail: conic gradients draw nothing. Add a sweep gradient in Rust if mail needs them.
        void draw_conic_gradient(litehtml::uint_ptr, const litehtml::background_layer&,
                                 const litehtml::background_layer::conic_gradient&, const litehtml::clipping*) override
        {
        }

        void draw_borders(litehtml::uint_ptr, const litehtml::borders& b, const litehtml::position& pos, bool,
                          const litehtml::clipping* clip) override
        {
            apply_clip(clip);
            lh_borders out{border(b.left), border(b.top), border(b.right), border(b.bottom), radii(b.radius)};
            m_cb.borders(m_ctx, &out, rect(pos));
        }

        // Form controls in mail draw as their boxes and text only.
        void draw_combobox_marker(litehtml::uint_ptr, const litehtml::position&, const litehtml::web_color&,
                                  const litehtml::clipping*) override
        {
        }
        void draw_checkbox_marker(litehtml::uint_ptr, const litehtml::position&, const litehtml::web_color&,
                                  const litehtml::clipping*) override
        {
        }

        void set_caption(const char*) override {}
        void set_base_url(const char*) override {}
        void link(const std::shared_ptr<litehtml::document>&, const litehtml::element::ptr&) override {}
        void on_anchor_click(const char*, const litehtml::element::ptr&) override {}
        void on_mouse_event(const litehtml::element::ptr&, litehtml::mouse_event) override {}
        void set_cursor(const char*) override {}

        void transform_text(std::string& text, litehtml::text_transform tt) override
        {
            std::string out = text;
            m_cb.transform_text(m_ctx, &out, text.c_str(), static_cast<int32_t>(tt));
            text = out;
        }

        // Linked style sheets are never loaded: mail must not reach the network for them.
        void import_css(std::string&, const std::string&, std::string&) override {}

        // Pops every clip pushed by apply_clip. Called after each draw.
        void clear_clips()
        {
            for (size_t i = 0; i < m_clips.size(); i++)
            {
                m_cb.pop_clip(m_ctx);
            }
            m_clips.clear();
        }

        void get_viewport(litehtml::position& viewport) const override
        {
            viewport = litehtml::position(0, 0, width, height);
        }

        litehtml::element::ptr create_element(const char*, const litehtml::string_map&,
                                              const std::shared_ptr<litehtml::document>&) override
        {
            return nullptr;
        }

        void get_media_features(litehtml::media_features& media) const override
        {
            media.type = litehtml::media_type_screen;
            media.width = width;
            media.height = height;
            media.device_width = width;
            media.device_height = height;
            media.color = 8;
            media.monochrome = 0;
            media.color_index = 256;
            media.resolution = 96;
        }

        void get_language(std::string& language, std::string& culture) const override
        {
            language = "en";
            culture = "";
        }

    private:
        // One clip region as pushed to Rust. A region that clips one axis only (overflow-x or overflow-y) is open on
        // the other axis.
        struct clip_region
        {
            litehtml::position pos;
            litehtml::border_radiuses radius;

            bool operator==(const clip_region& o) const
            {
                const auto& a = radius;
                const auto& b = o.radius;
                return pos.x == o.pos.x && pos.y == o.pos.y && pos.width == o.pos.width &&
                       pos.height == o.pos.height && a.top_left_x == b.top_left_x && a.top_left_y == b.top_left_y &&
                       a.top_right_x == b.top_right_x && a.top_right_y == b.top_right_y &&
                       a.bottom_right_x == b.bottom_right_x && a.bottom_right_y == b.bottom_right_y &&
                       a.bottom_left_x == b.bottom_left_x && a.bottom_left_y == b.bottom_left_y;
            }
        };

        // Makes the Rust clip stack match `clip`: keeps the common outer regions, pops the rest and pushes the new
        // inner ones.
        void apply_clip(const litehtml::clipping* clip)
        {
            constexpr float open = 1e7f;
            std::vector<clip_region> wanted;
            litehtml::clipping::apply(clip, [&](const litehtml::clipping& c) {
                clip_region region{c.pos(), c.radius()};
                if (!c.clips_x())
                {
                    region.pos.x = -open;
                    region.pos.width = 2 * open;
                }
                if (!c.clips_y())
                {
                    region.pos.y = -open;
                    region.pos.height = 2 * open;
                }
                wanted.push_back(region);
            });
            // apply() lists the innermost region first; the stack keeps the outermost first.
            std::vector<clip_region> chain(wanted.rbegin(), wanted.rend());
            size_t keep = 0;
            while (keep < m_clips.size() && keep < chain.size() && m_clips[keep] == chain[keep])
            {
                keep++;
            }
            while (m_clips.size() > keep)
            {
                m_cb.pop_clip(m_ctx);
                m_clips.pop_back();
            }
            for (size_t i = keep; i < chain.size(); i++)
            {
                lh_radii out = radii(chain[i].radius);
                m_cb.push_clip(m_ctx, rect(chain[i].pos), &out);
                m_clips.push_back(chain[i]);
            }
        }

        const char* image_url(litehtml::uint_ptr id) const
        {
            return id >= 1 && id <= m_images.size() ? m_images[id - 1].c_str() : nullptr;
        }

        void gradient(const litehtml::background_layer& l, int32_t kind, float x0, float y0, float x1, float y1,
                      const std::vector<litehtml::background_layer::color_point>& points)
        {
            std::vector<lh_stop> stops;
            stops.reserve(points.size());
            for (const auto& p : points)
            {
                stops.push_back({p.offset, color(p.color)});
            }
            lh_layer out = layer(l);
            m_cb.gradient(m_ctx, &out, kind, x0, y0, x1, y1, stops.data(), stops.size());
        }

        lh_callbacks m_cb;
        void* m_ctx;
        const litehtml::element* m_text_el = nullptr;
        std::vector<clip_region> m_clips;
        std::vector<std::string> m_images;
        std::unordered_map<std::string, litehtml::uint_ptr> m_image_ids;
    };

    // Numbers every element in document order and maps the text pointers of the text elements. `block` is the index
    // of the nearest non-inline ancestor, or of the last `<br>` in it: text after a line break is a new line to copy.
    void map_texts(const litehtml::element::ptr& el, int32_t& block, int32_t& counter,
                   std::unordered_map<const litehtml::element*, text_info>& texts)
    {
        int32_t index = counter++;
        if (el->is_break())
        {
            block = index;
        }
        if (dynamic_cast<litehtml::el_text*>(el.get()))
        {
            texts[el.get()] = {index, block};
        }
        auto display = el->css().get_display();
        if (display != litehtml::display_inline && display != litehtml::display_inline_text)
        {
            int32_t inner = index;
            for (const auto& child : el->children())
            {
                map_texts(child, inner, counter, texts);
            }
            return;
        }
        for (const auto& child : el->children())
        {
            map_texts(child, block, counter, texts);
        }
    }
    // True when the element tree nests deeper than `limit`. Iterative, so a deep tree cannot overflow the stack here.
    bool too_deep(const litehtml::element::ptr& root, size_t limit)
    {
        std::vector<std::pair<litehtml::element*, size_t>> stack{{root.get(), 1}};
        while (!stack.empty())
        {
            auto [el, depth] = stack.back();
            stack.pop_back();
            if (depth > limit)
            {
                return true;
            }
            for (const auto& child : el->children())
            {
                stack.emplace_back(child.get(), depth + 1);
            }
        }
        return false;
    }
}  // namespace

struct lh_doc
{
    // The document goes before the container: its destructor still calls the container.
    std::unique_ptr<container> host;
    litehtml::document::ptr doc;

    ~lh_doc()
    {
        doc.reset();
    }
};

extern "C" {

// Parses `html` with the litehtml master sheet plus `extra_css`. Returns null on failure.
lh_doc* lh_create(const char* html, const char* extra_css, float width, float height, const lh_callbacks* cb,
                  void* ctx)
{
    try
    {
        auto out = std::make_unique<lh_doc>();
        out->host = std::make_unique<container>(cb, ctx);
        out->host->width = width;
        out->host->height = height;
        std::string master = std::string(litehtml::master_css) + "\n" + extra_css;
        // The text is UTF-8 already: a `<meta charset>` in the mail must not decode it again. Every document lays out
        // in no-quirks mode, as mail does (prepare gives it `<!DOCTYPE html>`), the plain-text fallback and other HTML
        // without a doctype too: a leading doctype wins, and the parser ignores any later one.
        litehtml::estring text(std::string("<!DOCTYPE html>") + html, litehtml::encoding::utf_8,
                               litehtml::confidence::certain);
        out->doc = litehtml::document::createFromString(text, out->host.get(), master);
        if (!out->doc || !out->doc->root() || too_deep(out->doc->root(), max_depth))
        {
            return nullptr;
        }
        return out.release();
    }
    catch (...)
    {
        return nullptr;
    }
}

void lh_destroy(lh_doc* doc)
{
    try
    {
        delete doc;
    }
    catch (...)
    {
    }
}

// Lays out at `width` CSS px, with a viewport of `width` x `height` for media queries. Gives the document size.
// Returns 0 on failure, or when the layout takes longer than `budget_ms`.
int32_t lh_render(lh_doc* doc, float width, float height, uint32_t budget_ms, float* out_width, float* out_height)
{
    try
    {
        doc->host->work = 0;
        doc->host->deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(budget_ms);
        bool media = doc->host->width != width || doc->host->height != height;
        doc->host->width = width;
        doc->host->height = height;
        if (media)
        {
            doc->doc->media_changed();
        }
        doc->doc->render(width);
        doc->host->deadline = std::chrono::steady_clock::time_point::max();
        *out_width = doc->doc->width();
        *out_height = doc->doc->height();
        return 1;
    }
    catch (...)
    {
        return 0;
    }
}

// Draws the whole document through the callbacks. Returns 0 on failure.
int32_t lh_draw(lh_doc* doc)
{
    try
    {
        doc->host->texts.clear();
        int32_t counter = 0;
        int32_t block = 0;
        map_texts(doc->doc->root(), block, counter, doc->host->texts);
        doc->doc->draw(0, 0, 0, nullptr);
        doc->host->clear_clips();
        return 1;
    }
    catch (...)
    {
        doc->host->clear_clips();
        return 0;
    }
}

// The `href` of the nearest `<a>` at or around the element at (x, y) CSS px, or null. The text lives as long as the
// document.
const char* lh_href_at(lh_doc* doc, float x, float y)
{
    try
    {
        auto render = doc->doc->root_render();
        if (!render)
        {
            return nullptr;
        }
        for (auto el = render->get_element_by_point(x, y, x, y, x, y, nullptr); el; el = el->parent())
        {
            const char* tag = el->get_tagName();
            if (tag && std::string(tag) == "a")
            {
                if (const char* href = el->get_attr("href"))
                {
                    return href;
                }
            }
        }
        return nullptr;
    }
    catch (...)
    {
        return nullptr;
    }
}

// The top of the first element that matches `selector`, in CSS px. Returns 0 when none matches.
int32_t lh_element_top(lh_doc* doc, const char* selector, float* top)
{
    try
    {
        auto el = doc->doc->root()->select_one(selector);
        if (!el || !el->get_render_item())
        {
            return 0;
        }
        *top = el->get_placement().y;
        return 1;
    }
    catch (...)
    {
        return 0;
    }
}

// Sets a std::string that the shim passed to Rust.
void lh_string_assign(void* out, const char* bytes, size_t len)
{
    try
    {
        static_cast<std::string*>(out)->assign(bytes, len);
    }
    catch (...)
    {
    }
}

}  // extern "C"
