// The live drawing of mail: Direct2D into the composition swap chain of a XAML SwapChainPanel.
//
// The Rust core makes a flat command stream of the laid-out document (render/lite/scene.rs). The presenter keeps it
// and, on every frame, draws only what shows in the viewport, then presents. A resize or a scroll is therefore a fresh
// draw at the new size, never a stretched or stale bitmap, as in a browser. Images are Direct2D bitmaps made once per
// document, and animated GIFs choose their frame from a clock at each draw.
//
// Text is DirectWrite, and litehtml measures it here too (lh_dw_metrics and lh_dw_shape, called by render/text.rs on
// the render thread): one factory, one choice of family, one way to make a text layout. So the words sit where they
// were measured, and hit tests, selection and copy agree with what shows. Grayscale antialiasing: composition swap
// chains have no ClearType.
//
// The swap chain uses DXGI_SCALING_STRETCH, as composition swap chains must, with a matrix transform of 1 / scale, so
// the panel shows its device pixels 1:1 and nothing ever stretches. One Direct3D and Direct2D device serves every
// presenter of the process; a lost device is made again once, and every presenter then asks for its scene again.
//
// The ideas follow GPUI (Apache-2.0, zed-industries/gpui): a flip-model composition swap chain, a synchronous resize
// of the buffers followed by a draw, and a draw of the visible scene on every frame. No code is copied.
//
// The presenter runs on the UI thread of the panel. The measures run on the render thread and share only the
// DirectWrite factory and the choice of family, under a lock. No C++ exception leaves an extern "C" function. Mail text
// is never logged.

#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_3.h>
#include <d2d1_1.h>
#include <d2d1_1helper.h>
#include <dwrite_1.h>
#include <windows.ui.xaml.media.dxinterop.h>
#include <wrl/client.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{
    enum : uint8_t
    {
        PUSH = 1,
        POP = 2,
        ROOT = 3,
        FILL = 4,
        GRADIENT = 5,
        IMAGE = 6,
        BORDER = 7,
        MARKER = 8,
        TEXT = 9,
        IMAGE_DATA = 10,
        FONT = 11,
        USED = 12,
    };

    // One drawing command. The fields mean what the tag says (see render/lite/scene.rs); `box` is its extent in CSS px,
    // for culling.
    struct Cmd
    {
        uint8_t tag = 0;
        uint8_t a = 0;
        uint8_t b = 0;
        uint32_t font = 0;
        uint64_t key = 0;
        D2D1_RECT_F box{};
        D2D1_RECT_F r{};
        D2D1_RECT_F o{};
        float v[8]{};
        D2D1_COLOR_F c[4]{};
        std::vector<D2D1_GRADIENT_STOP> stops;
        std::vector<std::pair<float, float>> lines;
        std::wstring text;
    };

    struct Frame
    {
        uint32_t delay = 0;
        ComPtr<ID2D1Bitmap1> bitmap;
    };

    struct Image
    {
        uint32_t width = 0;
        uint32_t height = 0;
        std::vector<Frame> frames;
        uint64_t total = 0;
        // An animated image plays from when its data came, so a new scene does not restart it.
        std::chrono::steady_clock::time_point start = std::chrono::steady_clock::now();
    };

    struct Layout
    {
        ComPtr<IDWriteTextLayout> layout;
        float baseline = 0;
    };

    struct Reader
    {
        const uint8_t* p;
        const uint8_t* end;
        bool ok = true;

        template <class T>
        T get()
        {
            T v{};
            if (static_cast<size_t>(end - p) < sizeof(T))
            {
                ok = false;
                p = end;
                return v;
            }
            std::memcpy(&v, p, sizeof(T));
            p += sizeof(T);
            return v;
        }

        uint8_t u8() { return get<uint8_t>(); }
        uint32_t u32() { return get<uint32_t>(); }
        uint64_t u64() { return get<uint64_t>(); }
        float f() { return get<float>(); }

        D2D1_RECT_F rect()
        {
            float x = f();
            float y = f();
            float w = f();
            float h = f();
            return {x, y, x + w, y + h};
        }

        D2D1_COLOR_F color()
        {
            float r = u8() / 255.0f;
            float g = u8() / 255.0f;
            float b = u8() / 255.0f;
            float a = u8() / 255.0f;
            return {r, g, b, a};
        }

        const uint8_t* take(size_t n)
        {
            if (static_cast<size_t>(end - p) < n)
            {
                ok = false;
                p = end;
                return nullptr;
            }
            const uint8_t* q = p;
            p += n;
            return q;
        }
    };

    std::wstring widen(const uint8_t* bytes, size_t len)
    {
        if (!bytes || len == 0)
        {
            return {};
        }
        int n = MultiByteToWideChar(CP_UTF8, 0, reinterpret_cast<const char*>(bytes), static_cast<int>(len), nullptr, 0);
        std::wstring out(static_cast<size_t>(std::max(n, 0)), L'\0');
        if (n > 0)
        {
            MultiByteToWideChar(CP_UTF8, 0, reinterpret_cast<const char*>(bytes), static_cast<int>(len), out.data(), n);
        }
        return out;
    }

    bool hits(const D2D1_RECT_F& a, const D2D1_RECT_F& b)
    {
        return a.left <= b.right && b.left <= a.right && a.top <= b.bottom && b.top <= a.bottom;
    }

    bool same(const D2D1_COLOR_F& a, const D2D1_COLOR_F& b)
    {
        return a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;
    }

    std::wstring lower(std::wstring s)
    {
        for (auto& ch : s)
        {
            ch = static_cast<wchar_t>(towlower(ch));
        }
        return s;
    }

    // =========================================================================
    // TEXT, SHARED BY THE MEASURES AND THE PRESENTER
    // =========================================================================

    // A font as litehtml asked for it, after the choice of family.
    struct FontSpec
    {
        std::wstring family;
        float size = 0;
        int weight = 400;
        bool italic = false;
        float spacing = 0;
        std::wstring key;
    };

    // Guards the system font collection and the family choices.
    std::mutex g_text_lock;

    // The shared DirectWrite factory, made once. DirectWrite factories are safe from any thread.
    IDWriteFactory* factory()
    {
        // Never freed: at exit Windows reclaims it, and a release then can hang (see g_device).
        static ComPtr<IDWriteFactory>& made = *new ComPtr<IDWriteFactory>([]
        {
            ComPtr<IDWriteFactory> f;
            DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                                reinterpret_cast<IUnknown**>(f.GetAddressOf()));
            return f;
        }());
        return made.Get();
    }

    // The installed fonts. The caller holds g_text_lock.
    IDWriteFontCollection* system_fonts()
    {
        static ComPtr<IDWriteFontCollection>& fonts = *new ComPtr<IDWriteFontCollection>;
        if (!fonts && factory())
        {
            factory()->GetSystemFontCollection(&fonts, FALSE);
        }
        return fonts.Get();
    }

    // The first installed family of a CSS font-family list, or Segoe UI. Generic names map to the Windows fonts that
    // browsers use.
    std::wstring resolve(const std::wstring& css)
    {
        std::lock_guard<std::mutex> hold(g_text_lock);
        static std::unordered_map<std::wstring, std::wstring> known;
        auto before = known.find(css);
        if (before != known.end())
        {
            return before->second;
        }
        std::wstring found = L"Segoe UI";
        size_t at = 0;
        bool done = false;
        while (!done && at <= css.size())
        {
            size_t comma = css.find(L',', at);
            std::wstring name = css.substr(at, comma == std::wstring::npos ? std::wstring::npos : comma - at);
            at = comma == std::wstring::npos ? css.size() + 1 : comma + 1;
            size_t first = name.find_first_not_of(L" \t\"'");
            size_t last = name.find_last_not_of(L" \t\"'");
            if (first == std::wstring::npos)
            {
                continue;
            }
            name = name.substr(first, last - first + 1);
            std::wstring key = lower(name);
            if (key == L"sans-serif" || key == L"system-ui" || key == L"ui-sans-serif" || key == L"-apple-system" ||
                key == L"blinkmacsystemfont")
            {
                name = L"Segoe UI";
            }
            else if (key == L"serif" || key == L"ui-serif")
            {
                name = L"Times New Roman";
            }
            else if (key == L"monospace" || key == L"ui-monospace")
            {
                name = L"Consolas";
            }
            else if (key == L"cursive")
            {
                name = L"Segoe Script";
            }
            else if (key == L"fantasy")
            {
                name = L"Impact";
            }
            else if (key == L"helvetica" || key == L"helvetica neue")
            {
                name = L"Arial";
            }
            UINT32 index = 0;
            BOOL exists = FALSE;
            IDWriteFontCollection* fonts = system_fonts();
            if (fonts && SUCCEEDED(fonts->FindFamilyName(name.c_str(), &index, &exists)) && exists)
            {
                found = name;
                done = true;
            }
        }
        if (known.size() > 4096)
        {
            known.clear();
        }
        known[css] = found;
        return found;
    }

    // The font of a UTF-8 CSS family list at a size, weight, style and letter spacing. The measures and the scene make
    // their fonts here, so both pick the same family and weight.
    FontSpec make_spec(const uint8_t* family, size_t len, float size, float weight, bool italic, float spacing)
    {
        FontSpec font;
        font.family = resolve(widen(family, len));
        font.size = size;
        font.weight = static_cast<int>(std::clamp(weight, 1.0f, 999.0f));
        font.italic = italic;
        font.spacing = spacing;
        font.key = font.family + L"|" + std::to_wstring(font.size) + L"|" + std::to_wstring(font.weight) +
                   (font.italic ? L"|i|" : L"|n|") + std::to_wstring(font.spacing);
        return font;
    }

    // The text format of a font, made once per thread: the render thread and the UI thread each keep their own.
    IDWriteTextFormat* format_for(const FontSpec& font)
    {
        thread_local std::unordered_map<std::wstring, ComPtr<IDWriteTextFormat>> formats;
        // Each mail brings its own sizes and families, so the map is bounded as `resolve` is. A layout keeps its own
        // reference to its format, so the ones in use stay alive.
        if (formats.size() > 4096 && !formats.count(font.key))
        {
            formats.clear();
        }
        ComPtr<IDWriteTextFormat>& format = formats[font.key];
        if (!format && font.size > 0 && factory())
        {
            if (SUCCEEDED(factory()->CreateTextFormat(font.family.c_str(), nullptr,
                                                      static_cast<DWRITE_FONT_WEIGHT>(font.weight),
                                                      font.italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL,
                                                      DWRITE_FONT_STRETCH_NORMAL, font.size, L"en-us", &format)))
            {
                format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
            }
        }
        return format.Get();
    }

    // One line of text in a font, with the letter spacing after each cluster as CSS adds it. The measure and the draw
    // of a word both come from here, so they agree.
    ComPtr<IDWriteTextLayout> make_layout(const FontSpec& font, const wchar_t* text, UINT32 len)
    {
        ComPtr<IDWriteTextLayout> layout;
        IDWriteTextFormat* format = format_for(font);
        if (!format || len == 0 || FAILED(factory()->CreateTextLayout(text, len, format, 100000.0f, 10000.0f, &layout)))
        {
            return nullptr;
        }
        if (font.spacing != 0)
        {
            ComPtr<IDWriteTextLayout1> one;
            if (SUCCEEDED(layout.As(&one)))
            {
                one->SetCharacterSpacing(0, font.spacing, 0, {0, len});
            }
        }
        return layout;
    }

    // The clusters of a layout in text order, each with its UTF-16 length and advance.
    std::vector<DWRITE_CLUSTER_METRICS> clusters(IDWriteTextLayout* layout)
    {
        UINT32 count = 0;
        layout->GetClusterMetrics(nullptr, 0, &count);
        std::vector<DWRITE_CLUSTER_METRICS> out(count);
        if (count == 0 || FAILED(layout->GetClusterMetrics(out.data(), count, &count)))
        {
            out.clear();
        }
        return out;
    }

    // The design metrics of the face that the font draws with.
    bool face_metrics(const FontSpec& font, DWRITE_FONT_METRICS* out)
    {
        std::lock_guard<std::mutex> hold(g_text_lock);
        IDWriteFontCollection* fonts = system_fonts();
        UINT32 index = 0;
        BOOL exists = FALSE;
        ComPtr<IDWriteFontFamily> family;
        ComPtr<IDWriteFont> match;
        if (!fonts || FAILED(fonts->FindFamilyName(font.family.c_str(), &index, &exists)) || !exists ||
            FAILED(fonts->GetFontFamily(index, &family)) ||
            FAILED(family->GetFirstMatchingFont(static_cast<DWRITE_FONT_WEIGHT>(font.weight),
                                                DWRITE_FONT_STRETCH_NORMAL,
                                                font.italic ? DWRITE_FONT_STYLE_ITALIC : DWRITE_FONT_STYLE_NORMAL,
                                                &match)))
        {
            return false;
        }
        match->GetMetrics(out);
        return out->designUnitsPerEm > 0;
    }

    // =========================================================================
    // THE DEVICE, ONE FOR ALL PRESENTERS, ON THE UI THREAD
    // =========================================================================

    struct Device
    {
        ComPtr<ID3D11Device> d3d;
        ComPtr<IDXGIFactory2> dxgi;
        ComPtr<ID2D1Factory1> d2d;
        ComPtr<ID2D1Device> device;
        ComPtr<ID2D1DeviceContext> dc;
        ComPtr<ID2D1SolidColorBrush> brush;
        // Goes up each time the device is made, so each presenter sees that its swap chain and images are gone.
        uint32_t generation = 0;
        bool lost = false;
    };

    // Never freed on purpose. Freed by the DLL's exit cleanup, after Windows has already ended the graphics driver's
    // threads, the release waits on them forever and the process never exits. Windows reclaims it with the process.
    Device& g_device = *new Device;

    void drop_device()
    {
        g_device.brush.Reset();
        g_device.dc.Reset();
        g_device.device.Reset();
        g_device.dxgi.Reset();
        g_device.d3d.Reset();
        g_device.d2d.Reset();
    }

    // Makes the device: hardware, else WARP. False when neither starts; the app then draws tiles.
    bool make_device()
    {
        drop_device();
        D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1,
                                      D3D_FEATURE_LEVEL_10_0};
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_SINGLETHREADED;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels, ARRAYSIZE(levels),
                                       D3D11_SDK_VERSION, &g_device.d3d, nullptr, nullptr);
        if (FAILED(hr))
        {
            hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, flags, levels, ARRAYSIZE(levels),
                                   D3D11_SDK_VERSION, &g_device.d3d, nullptr, nullptr);
        }
        ComPtr<IDXGIDevice> dxgi_device;
        ComPtr<IDXGIAdapter> adapter;
        bool ok = SUCCEEDED(hr) && SUCCEEDED(g_device.d3d.As(&dxgi_device)) &&
                  SUCCEEDED(dxgi_device->GetAdapter(&adapter)) &&
                  SUCCEEDED(adapter->GetParent(IID_PPV_ARGS(&g_device.dxgi))) &&
                  SUCCEEDED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, IID_PPV_ARGS(&g_device.d2d))) &&
                  SUCCEEDED(g_device.d2d->CreateDevice(dxgi_device.Get(), &g_device.device)) &&
                  SUCCEEDED(g_device.device->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &g_device.dc)) &&
                  SUCCEEDED(g_device.dc->CreateSolidColorBrush(D2D1::ColorF(0, 0, 0, 1), &g_device.brush)) &&
                  factory() != nullptr;
        if (!ok)
        {
            drop_device();
            return false;
        }
        g_device.dc->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        ++g_device.generation;
        g_device.lost = false;
        return true;
    }

    // =========================================================================
    // THE PRESENTER OF ONE PANEL
    // =========================================================================

    class Presenter
    {
    public:
        bool init(IUnknown* panel_unknown);
        ~Presenter();
        int32_t set_scene(const uint8_t* data, size_t len, bool reset);
        int32_t add_image(const uint8_t* data, size_t len);
        int32_t draw(float top, uint32_t w, uint32_t h, float scale, uint32_t paper, bool animate, float* next_ms);

    private:
        int32_t adopt();
        void release_swap();
        bool ensure_swap(uint32_t w, uint32_t h, float scale);
        void paint(const D2D1_RECT_F& view, bool animate, float* next_ms);
        void border(const Cmd& c);
        void text(const Cmd& c);
        void image(const Cmd& c, bool animate, float* next_ms);
        void gradient(const Cmd& c);
        void marker(const Cmd& c);
        ComPtr<ID2D1Geometry> shape(const D2D1_RECT_F& r, float tl, float tr, float br, float bl);
        ComPtr<ID2D1Geometry> polygon(const D2D1_POINT_2F* pts, int n);
        Layout* layout_for(const FontSpec& font, const std::wstring& text);
        float snap(float v) const { return std::round(v * m_scale) / m_scale; }

        ComPtr<ISwapChainPanelNative> m_panel;
        ComPtr<IDXGISwapChain1> m_swap;
        // The shared device's context, factory and brush, set at each draw.
        ID2D1DeviceContext* m_dc = nullptr;
        ID2D1Factory1* m_d2d = nullptr;
        ID2D1SolidColorBrush* m_brush = nullptr;
        uint32_t m_generation = 0;
        // True once the presenter counts as a user of the device.
        bool m_counted = false;
        uint32_t m_w = 0;
        uint32_t m_h = 0;
        float m_scale = 1;
        // The scale of the matrix transform of the swap chain, or 0 before it is set.
        float m_matrix = 0;
        // Signaled when the swap chain can take a frame without waiting (frame latency 1).
        HANDLE m_wait = nullptr;

        std::vector<Cmd> m_cmds;
        std::unordered_map<uint32_t, FontSpec> m_fonts;
        std::unordered_map<uint64_t, Image> m_images;
        // The images of the scene; data for any other goes.
        std::unordered_set<uint64_t> m_used;
        std::unordered_map<std::wstring, Layout> m_layouts;
    };

    bool Presenter::init(IUnknown* panel_unknown)
    {
        if (!panel_unknown || FAILED(panel_unknown->QueryInterface(IID_PPV_ARGS(&m_panel))))
        {
            return false;
        }
        if (!g_device.dc && !make_device())
        {
            return false;
        }
        m_counted = true;
        m_generation = g_device.generation;
        return true;
    }

    Presenter::~Presenter()
    {
        if (!m_counted)
        {
            return;
        }
        // The device stays for the next presenter: making it again on each message costs tens of ms.
        release_swap();
        m_images.clear();
        m_layouts.clear();
    }

    // Takes the device as it is now. -5 when it was lost and does not come back. -4 when it was made again since this
    // presenter last used it: its swap chain and images are gone, and the app sends a reset scene.
    int32_t Presenter::adopt()
    {
        if ((g_device.lost || !g_device.dc) && !make_device())
        {
            return -5;
        }
        if (m_generation != g_device.generation)
        {
            release_swap();
            m_images.clear();
            m_cmds.clear();
            m_generation = g_device.generation;
            return -4;
        }
        m_dc = g_device.dc.Get();
        m_d2d = g_device.d2d.Get();
        m_brush = g_device.brush.Get();
        return 0;
    }

    // Detaches the swap chain from the panel and frees its buffers.
    void Presenter::release_swap()
    {
        if (m_swap)
        {
            if (g_device.dc)
            {
                g_device.dc->SetTarget(nullptr);
            }
            m_panel->SetSwapChain(nullptr);
            m_swap.Reset();
        }
        if (m_wait)
        {
            CloseHandle(m_wait);
            m_wait = nullptr;
        }
        m_w = m_h = 0;
        m_matrix = 0;
    }

    // Makes the swap chain, or resizes it synchronously, to `w` x `h` device px, and sets its matrix transform to
    // 1 / scale, so the panel shows the pixels 1:1.
    bool Presenter::ensure_swap(uint32_t w, uint32_t h, float scale)
    {
        w = std::clamp<uint32_t>(w, 1, 16384);
        h = std::clamp<uint32_t>(h, 1, 16384);
        if (m_swap && (w != m_w || h != m_h))
        {
            // The buffers must have no reference left. The target bitmap is made again each frame.
            g_device.dc->SetTarget(nullptr);
            HRESULT hr =
                m_swap->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT);
            if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
            {
                g_device.lost = true;
            }
            if (FAILED(hr))
            {
                return false;
            }
        }
        else if (!m_swap)
        {
            DXGI_SWAP_CHAIN_DESC1 d{};
            d.Width = w;
            d.Height = h;
            d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            d.SampleDesc.Count = 1;
            d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            d.BufferCount = 2;
            d.Scaling = DXGI_SCALING_STRETCH;
            d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            d.AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED;
            // One frame in flight at most, and a waitable object to skip a frame instead of blocking in Present.
            d.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
            ComPtr<IDXGISwapChain2> two;
            if (FAILED(g_device.dxgi->CreateSwapChainForComposition(g_device.d3d.Get(), &d, nullptr, &m_swap)) ||
                FAILED(m_swap.As(&two)) || FAILED(two->SetMaximumFrameLatency(1)) ||
                FAILED(m_panel->SetSwapChain(m_swap.Get())))
            {
                m_swap.Reset();
                return false;
            }
            m_wait = two->GetFrameLatencyWaitableObject();
            m_matrix = 0;
        }
        m_w = w;
        m_h = h;
        if (m_matrix != scale)
        {
            ComPtr<IDXGISwapChain2> two;
            DXGI_MATRIX_3X2_F inverse{1.0f / scale, 0, 0, 1.0f / scale, 0, 0};
            if (FAILED(m_swap.As(&two)) || FAILED(two->SetMatrixTransform(&inverse)))
            {
                return false;
            }
            m_matrix = scale;
        }
        return true;
    }

    // =========================================================================
    // THE SCENE
    // =========================================================================

    int32_t Presenter::set_scene(const uint8_t* data, size_t len, bool reset)
    {
        if (int32_t code = adopt(); code != 0)
        {
            return code;
        }
        Reader rd{data, data + len};
        std::vector<Cmd> cmds;
        std::unordered_map<uint32_t, FontSpec> fonts;
        std::unordered_set<uint64_t> used;
        if (reset)
        {
            m_images.clear();
        }
        while (rd.ok && rd.p < rd.end)
        {
            Cmd c;
            c.tag = rd.u8();
            switch (c.tag)
            {
            case PUSH:
                c.r = c.box = rd.rect();
                for (int i = 0; i < 4; ++i)
                {
                    c.v[i] = rd.f();
                }
                break;
            case POP:
                break;
            case ROOT:
                c.c[0] = rd.color();
                break;
            case FILL:
                c.r = c.box = rd.rect();
                c.c[0] = rd.color();
                break;
            case GRADIENT:
            {
                c.a = rd.u8();
                for (int i = 0; i < 4; ++i)
                {
                    c.v[i] = rd.f();
                }
                uint32_t n = rd.u32();
                if (n > 4096)
                {
                    rd.ok = false;
                    break;
                }
                float last = 0;
                for (uint32_t i = 0; i < n && rd.ok; ++i)
                {
                    float offset = std::clamp(rd.f(), 0.0f, 1.0f);
                    offset = std::max(offset, last);
                    last = offset;
                    c.stops.push_back({offset, rd.color()});
                }
                c.r = c.box = rd.rect();
                break;
            }
            case IMAGE:
                c.key = rd.u64();
                c.r = c.box = rd.rect();
                c.o = rd.rect();
                c.a = rd.u8();
                c.b = rd.u8();
                break;
            case BORDER:
                c.r = c.box = rd.rect();
                for (int i = 0; i < 4; ++i)
                {
                    c.v[i] = rd.f();
                }
                for (int i = 0; i < 4; ++i)
                {
                    c.c[i] = rd.color();
                }
                for (int i = 4; i < 8; ++i)
                {
                    c.v[i] = rd.f();
                }
                break;
            case MARKER:
                c.a = rd.u8();
                c.c[0] = rd.color();
                c.r = c.box = rd.rect();
                break;
            case TEXT:
            {
                c.font = rd.u32();
                c.c[0] = rd.color();
                c.c[1] = rd.color();
                c.v[0] = rd.f();
                c.v[1] = rd.f();
                c.v[2] = rd.f();
                uint32_t n = rd.u32();
                if (n > 8)
                {
                    rd.ok = false;
                    break;
                }
                for (uint32_t i = 0; i < n; ++i)
                {
                    float offset = rd.f();
                    float thickness = rd.f();
                    c.lines.emplace_back(offset, thickness);
                }
                uint32_t size = rd.u32();
                c.text = widen(rd.take(size), size);
                auto font = fonts.find(c.font);
                float em = font == fonts.end() ? 16.0f : font->second.size;
                c.box = {c.v[0] - em, c.v[1] - em * 1.6f, c.v[0] + c.v[2] + em, c.v[1] + em * 0.8f};
                break;
            }
            case FONT:
            {
                uint32_t id = rd.u32();
                float font_size = rd.f();
                float weight = rd.f();
                bool italic = rd.u8() != 0;
                float spacing = rd.f();
                uint32_t size = rd.u32();
                const uint8_t* css = rd.take(size);
                if (rd.ok)
                {
                    fonts[id] = make_spec(css, size, font_size, weight, italic, spacing);
                }
                continue;
            }
            case USED:
            {
                uint32_t n = rd.u32();
                for (uint32_t i = 0; i < n && rd.ok; ++i)
                {
                    used.insert(rd.u64());
                }
                continue;
            }
            default:
                rd.ok = false;
                break;
            }
            if (rd.ok)
            {
                cmds.push_back(std::move(c));
            }
        }
        if (!rd.ok)
        {
            return -2;
        }
        for (auto it = m_images.begin(); it != m_images.end();)
        {
            it = used.count(it->first) ? std::next(it) : m_images.erase(it);
        }
        m_cmds = std::move(cmds);
        m_fonts = std::move(fonts);
        m_used = std::move(used);
        return 0;
    }

    // One image data record (key, width, height, frame count, frames of delay ms and premultiplied BGRA), uploaded a
    // few per frame after its scene. Data for an image that the scene no longer uses goes.
    int32_t Presenter::add_image(const uint8_t* data, size_t len)
    {
        if (int32_t code = adopt(); code != 0)
        {
            return code;
        }
        Reader rd{data, data + len};
        if (rd.u8() != IMAGE_DATA)
        {
            return -2;
        }
        uint64_t key = rd.u64();
        Image image;
        image.width = rd.u32();
        image.height = rd.u32();
        uint32_t frames = rd.u32();
        uint64_t bytes = static_cast<uint64_t>(image.width) * image.height * 4;
        if (!rd.ok || image.width == 0 || image.height == 0 || frames == 0 || frames > 1000 || bytes > (160u << 20))
        {
            return -2;
        }
        if (!m_used.count(key))
        {
            return 0;
        }
        for (uint32_t i = 0; i < frames && rd.ok; ++i)
        {
            Frame frame;
            frame.delay = rd.u32();
            const uint8_t* pixels = rd.take(static_cast<size_t>(bytes));
            if (!pixels)
            {
                break;
            }
            D2D1_BITMAP_PROPERTIES1 props = D2D1::BitmapProperties1(
                D2D1_BITMAP_OPTIONS_NONE, D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
                96.0f, 96.0f);
            // A frame that does not make (past the size of a GPU texture) is skipped.
            if (SUCCEEDED(m_dc->CreateBitmap(D2D1::SizeU(image.width, image.height), pixels, image.width * 4, &props,
                                             &frame.bitmap)))
            {
                image.total += std::max<uint32_t>(frame.delay, 1);
                image.frames.push_back(std::move(frame));
            }
        }
        m_images[key] = std::move(image);
        return 0;
    }

    // The layout of a word as litehtml measured it (make_layout), with its baseline, kept across frames.
    Layout* Presenter::layout_for(const FontSpec& font, const std::wstring& text)
    {
        std::wstring key = font.key + L"\x1" + text;
        auto known = m_layouts.find(key);
        if (known != m_layouts.end())
        {
            return known->second.layout ? &known->second : nullptr;
        }
        if (m_layouts.size() > 8000)
        {
            m_layouts.clear();
        }
        Layout out;
        out.layout = make_layout(font, text.c_str(), static_cast<UINT32>(text.size()));
        if (out.layout)
        {
            DWRITE_LINE_METRICS lm{};
            UINT32 count = 0;
            out.layout->GetLineMetrics(&lm, 1, &count);
            out.baseline = lm.baseline;
        }
        Layout& slot = m_layouts[key] = std::move(out);
        return slot.layout ? &slot : nullptr;
    }

    // =========================================================================
    // THE FRAME
    // =========================================================================

    // `top` is the CSS px row of the document at the top of the swap chain. A width or height of 0 frees the buffers.
    int32_t Presenter::draw(float top, uint32_t w, uint32_t h, float scale, uint32_t paper, bool animate,
                            float* next_ms)
    {
        *next_ms = 0;
        if (w == 0 || h == 0)
        {
            release_swap();
            return 0;
        }
        // A new device: the swap chain and the images belonged to the old one, so the app sends the scene again.
        if (int32_t code = adopt(); code != 0)
        {
            return code;
        }
        if (!m_dc || scale <= 0)
        {
            return -2;
        }
        if (!ensure_swap(w, h, scale))
        {
            return g_device.lost ? -4 : -2;
        }
        // The last frame is still queued: skip this one rather than block the UI thread in Present.
        if (m_wait && WaitForSingleObjectEx(m_wait, 0, TRUE) == WAIT_TIMEOUT)
        {
            return 1;
        }
        m_scale = scale;
        ComPtr<IDXGISurface> surface;
        ComPtr<ID2D1Bitmap1> target;
        D2D1_BITMAP_PROPERTIES1 props = D2D1::BitmapProperties1(
            D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96.0f * scale, 96.0f * scale);
        if (FAILED(m_swap->GetBuffer(0, IID_PPV_ARGS(&surface))) ||
            FAILED(m_dc->CreateBitmapFromDxgiSurface(surface.Get(), &props, &target)))
        {
            return -2;
        }
        // A whole device pixel, so the text never sits between two pixel rows.
        float css_top = snap(top);
        D2D1_RECT_F view = {0, css_top, m_w / scale, css_top + m_h / scale};
        m_dc->SetTarget(target.Get());
        m_dc->SetDpi(96.0f * scale, 96.0f * scale);
        m_dc->BeginDraw();
        m_dc->SetTransform(D2D1::Matrix3x2F::Identity());
        // The buffers are premultiplied, so the color of the paper scales with its alpha.
        float a = ((paper >> 24) & 255) / 255.0f;
        m_dc->Clear(D2D1::ColorF(((paper >> 16) & 255) / 255.0f * a, ((paper >> 8) & 255) / 255.0f * a,
                                 (paper & 255) / 255.0f * a, a));
        m_dc->SetTransform(D2D1::Matrix3x2F::Translation(0, -css_top));
        m_dc->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        paint(view, animate, next_ms);
        HRESULT hr = m_dc->EndDraw();
        m_dc->SetTarget(nullptr);
        target.Reset();
        surface.Reset();
        if (hr == D2DERR_RECREATE_TARGET)
        {
            g_device.lost = true;
            return -4;
        }
        hr = m_swap->Present(1, 0);
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
        {
            g_device.lost = true;
            return -4;
        }
        return SUCCEEDED(hr) ? 0 : -2;
    }

    void Presenter::paint(const D2D1_RECT_F& view, bool animate, float* next_ms)
    {
        // The open clips: true for a layer (rounded), false for an axis-aligned clip.
        std::vector<bool> clips;
        int skip = 0;
        for (const Cmd& c : m_cmds)
        {
            if (skip > 0)
            {
                skip += c.tag == PUSH ? 1 : c.tag == POP ? -1 : 0;
                continue;
            }
            if (c.tag == POP)
            {
                if (!clips.empty())
                {
                    if (clips.back())
                    {
                        m_dc->PopLayer();
                    }
                    else
                    {
                        m_dc->PopAxisAlignedClip();
                    }
                    clips.pop_back();
                }
                continue;
            }
            if (c.tag != ROOT && !hits(c.box, view))
            {
                skip = c.tag == PUSH ? 1 : 0;
                continue;
            }
            switch (c.tag)
            {
            case PUSH:
                if (c.v[0] > 0 || c.v[1] > 0 || c.v[2] > 0 || c.v[3] > 0)
                {
                    auto mask = shape(c.r, c.v[0], c.v[1], c.v[2], c.v[3]);
                    D2D1_LAYER_PARAMETERS1 layer = D2D1::LayerParameters1(
                        D2D1::InfiniteRect(), mask.Get(), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                    m_dc->PushLayer(&layer, nullptr);
                    clips.push_back(true);
                }
                else
                {
                    m_dc->PushAxisAlignedClip(c.r, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
                    clips.push_back(false);
                }
                break;
            case ROOT:
                m_brush->SetColor(c.c[0]);
                m_dc->FillRectangle(view, m_brush);
                break;
            case FILL:
                m_brush->SetColor(c.c[0]);
                m_dc->FillRectangle(c.r, m_brush);
                break;
            case GRADIENT:
                gradient(c);
                break;
            case IMAGE:
                image(c, animate, next_ms);
                break;
            case BORDER:
                border(c);
                break;
            case MARKER:
                marker(c);
                break;
            case TEXT:
                text(c);
                break;
            default:
                break;
            }
        }
        while (!clips.empty())
        {
            if (clips.back())
            {
                m_dc->PopLayer();
            }
            else
            {
                m_dc->PopAxisAlignedClip();
            }
            clips.pop_back();
        }
    }

    // A rectangle with circular corners, the radii cut down as CSS does when they do not fit.
    ComPtr<ID2D1Geometry> Presenter::shape(const D2D1_RECT_F& r, float tl, float tr, float br, float bl)
    {
        float w = r.right - r.left;
        float h = r.bottom - r.top;
        float f = 1.0f;
        auto fit = [&f](float room, float sum)
        {
            if (sum > room && sum > 0)
            {
                f = std::min(f, room / sum);
            }
        };
        fit(w, tl + tr);
        fit(w, bl + br);
        fit(h, tl + bl);
        fit(h, tr + br);
        tl = std::max(tl * f, 0.0f);
        tr = std::max(tr * f, 0.0f);
        br = std::max(br * f, 0.0f);
        bl = std::max(bl * f, 0.0f);
        ComPtr<ID2D1Geometry> out;
        if (tl <= 0 && tr <= 0 && br <= 0 && bl <= 0)
        {
            ComPtr<ID2D1RectangleGeometry> g;
            if (SUCCEEDED(m_d2d->CreateRectangleGeometry(r, &g)))
            {
                g.As(&out);
            }
            return out;
        }
        ComPtr<ID2D1PathGeometry> path;
        ComPtr<ID2D1GeometrySink> sink;
        if (FAILED(m_d2d->CreatePathGeometry(&path)) || FAILED(path->Open(&sink)))
        {
            return out;
        }
        auto arc = [&sink](float x, float y, float radius)
        {
            if (radius > 0)
            {
                sink->AddArc(D2D1::ArcSegment(D2D1::Point2F(x, y), D2D1::SizeF(radius, radius), 0,
                                              D2D1_SWEEP_DIRECTION_CLOCKWISE, D2D1_ARC_SIZE_SMALL));
            }
        };
        sink->BeginFigure(D2D1::Point2F(r.left + tl, r.top), D2D1_FIGURE_BEGIN_FILLED);
        sink->AddLine(D2D1::Point2F(r.right - tr, r.top));
        arc(r.right, r.top + tr, tr);
        sink->AddLine(D2D1::Point2F(r.right, r.bottom - br));
        arc(r.right - br, r.bottom, br);
        sink->AddLine(D2D1::Point2F(r.left + bl, r.bottom));
        arc(r.left, r.bottom - bl, bl);
        sink->AddLine(D2D1::Point2F(r.left, r.top + tl));
        arc(r.left + tl, r.top, tl);
        sink->EndFigure(D2D1_FIGURE_END_CLOSED);
        sink->Close();
        path.As(&out);
        return out;
    }

    ComPtr<ID2D1Geometry> Presenter::polygon(const D2D1_POINT_2F* pts, int n)
    {
        ComPtr<ID2D1Geometry> out;
        ComPtr<ID2D1PathGeometry> path;
        ComPtr<ID2D1GeometrySink> sink;
        if (FAILED(m_d2d->CreatePathGeometry(&path)) || FAILED(path->Open(&sink)))
        {
            return out;
        }
        sink->BeginFigure(pts[0], D2D1_FIGURE_BEGIN_FILLED);
        for (int i = 1; i < n; ++i)
        {
            sink->AddLine(pts[i]);
        }
        sink->EndFigure(D2D1_FIGURE_END_CLOSED);
        sink->Close();
        path.As(&out);
        return out;
    }

    // v: 0-3 the widths (left, top, right, bottom), 4-7 the radii (top-left, top-right, bottom-right, bottom-left).
    void Presenter::border(const Cmd& c)
    {
        const D2D1_RECT_F o = c.r;
        float l = c.v[0], t = c.v[1], r = c.v[2], b = c.v[3];
        D2D1_RECT_F i = {o.left + l, o.top + t, o.right - r, o.bottom - b};
        if (i.right < i.left)
        {
            std::swap(i.left, i.right);
        }
        if (i.bottom < i.top)
        {
            std::swap(i.top, i.bottom);
        }
        float tl = c.v[4], tr = c.v[5], br = c.v[6], bl = c.v[7];
        bool round = tl > 0 || tr > 0 || br > 0 || bl > 0;
        bool all = l > 0 && t > 0 && r > 0 && b > 0 && same(c.c[0], c.c[1]) && same(c.c[0], c.c[2]) &&
                   same(c.c[0], c.c[3]);
        ComPtr<ID2D1Geometry> ring;
        if (all || round)
        {
            ComPtr<ID2D1Geometry> outer = shape(o, tl, tr, br, bl);
            ComPtr<ID2D1Geometry> inner =
                shape(i, std::max(tl - std::max(l, t), 0.0f), std::max(tr - std::max(r, t), 0.0f),
                      std::max(br - std::max(r, b), 0.0f), std::max(bl - std::max(l, b), 0.0f));
            if (!outer || !inner)
            {
                return;
            }
            ID2D1Geometry* parts[2] = {outer.Get(), inner.Get()};
            ComPtr<ID2D1GeometryGroup> group;
            if (FAILED(m_d2d->CreateGeometryGroup(D2D1_FILL_MODE_ALTERNATE, parts, 2, &group)))
            {
                return;
            }
            group.As(&ring);
        }
        if (all)
        {
            m_brush->SetColor(c.c[0]);
            m_dc->FillGeometry(ring.Get(), m_brush);
            return;
        }
        // ponytail: dotted, dashed, double, groove, ridge, inset and outset draw as solid lines.
        D2D1_POINT_2F wedges[4][4] = {
            {{o.left, o.top}, {i.left, i.top}, {i.left, i.bottom}, {o.left, o.bottom}},
            {{o.left, o.top}, {o.right, o.top}, {i.right, i.top}, {i.left, i.top}},
            {{o.right, o.top}, {o.right, o.bottom}, {i.right, i.bottom}, {i.right, i.top}},
            {{o.left, o.bottom}, {i.left, i.bottom}, {i.right, i.bottom}, {o.right, o.bottom}},
        };
        for (int side = 0; side < 4; ++side)
        {
            if (c.v[side] <= 0)
            {
                continue;
            }
            auto wedge = polygon(wedges[side], 4);
            if (!wedge)
            {
                continue;
            }
            m_brush->SetColor(c.c[side]);
            if (!round)
            {
                m_dc->FillGeometry(wedge.Get(), m_brush);
                continue;
            }
            D2D1_LAYER_PARAMETERS1 layer =
                D2D1::LayerParameters1(D2D1::InfiniteRect(), wedge.Get(), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            m_dc->PushLayer(&layer, nullptr);
            m_dc->FillGeometry(ring.Get(), m_brush);
            m_dc->PopLayer();
        }
    }

    void Presenter::marker(const Cmd& c)
    {
        m_brush->SetColor(c.c[0]);
        D2D1_ELLIPSE e = D2D1::Ellipse(D2D1::Point2F((c.r.left + c.r.right) / 2, (c.r.top + c.r.bottom) / 2),
                                       (c.r.right - c.r.left) / 2, (c.r.bottom - c.r.top) / 2);
        if (c.a == 1)
        {
            m_dc->DrawEllipse(e, m_brush, 1.0f);
        }
        else if (c.a == 3)
        {
            m_dc->FillRectangle(c.r, m_brush);
        }
        else
        {
            m_dc->FillEllipse(e, m_brush);
        }
    }

    // v: the geometry as litehtml gave it. Linear: start x, y and end x, y. Radial: center x, y and radii x, y.
    void Presenter::gradient(const Cmd& c)
    {
        if (c.stops.empty())
        {
            return;
        }
        ComPtr<ID2D1GradientStopCollection1> stops;
        if (FAILED(m_dc->CreateGradientStopCollection(c.stops.data(), static_cast<UINT32>(c.stops.size()),
                                                      D2D1_COLOR_SPACE_SRGB, D2D1_COLOR_SPACE_SRGB,
                                                      D2D1_BUFFER_PRECISION_8BPC_UNORM, D2D1_EXTEND_MODE_CLAMP,
                                                      D2D1_COLOR_INTERPOLATION_MODE_PREMULTIPLIED, &stops)))
        {
            return;
        }
        ComPtr<ID2D1Brush> brush;
        if (c.a == 0)
        {
            ComPtr<ID2D1LinearGradientBrush> g;
            if (SUCCEEDED(m_dc->CreateLinearGradientBrush(
                    D2D1::LinearGradientBrushProperties(D2D1::Point2F(c.v[0], c.v[1]), D2D1::Point2F(c.v[2], c.v[3])),
                    stops.Get(), &g)))
            {
                g.As(&brush);
            }
        }
        else
        {
            ComPtr<ID2D1RadialGradientBrush> g;
            if (SUCCEEDED(m_dc->CreateRadialGradientBrush(
                    D2D1::RadialGradientBrushProperties(D2D1::Point2F(c.v[0], c.v[1]), D2D1::Point2F(0, 0),
                                                        std::max(c.v[2], 0.01f), std::max(c.v[3], 0.01f)),
                    stops.Get(), &g)))
            {
                g.As(&brush);
            }
        }
        if (brush)
        {
            m_dc->FillRectangle(c.r, brush.Get());
        }
    }

    // The frame of an animated image comes from the clock since its data came, and `next_ms` gets the time until the
    // soonest next frame. An image whose data is not up yet shows a faint placeholder.
    void Presenter::image(const Cmd& c, bool animate, float* next_ms)
    {
        auto found = m_images.find(c.key);
        if (found == m_images.end() || found->second.frames.empty())
        {
            m_brush->SetColor(D2D1::ColorF(0.5f, 0.5f, 0.5f, 0.12f));
            m_dc->FillRectangle(c.r, m_brush);
            return;
        }
        const Image& image = found->second;
        size_t at = 0;
        if (animate && c.b && image.frames.size() > 1 && image.total > 0)
        {
            auto elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - image.start)
                               .count();
            uint64_t pos = static_cast<uint64_t>(elapsed) % image.total;
            uint64_t end = 0;
            for (; at + 1 < image.frames.size(); ++at)
            {
                end += std::max<uint32_t>(image.frames[at].delay, 1);
                if (pos < end)
                {
                    break;
                }
            }
            end = 0;
            for (size_t k = 0; k <= at; ++k)
            {
                end += std::max<uint32_t>(image.frames[k].delay, 1);
            }
            float left = static_cast<float>(end > pos ? end - pos : 1);
            if (*next_ms == 0 || left < *next_ms)
            {
                *next_ms = left;
            }
        }
        D2D1_EXTEND_MODE x = (c.a & 1) ? D2D1_EXTEND_MODE_WRAP : D2D1_EXTEND_MODE_CLAMP;
        D2D1_EXTEND_MODE y = (c.a & 2) ? D2D1_EXTEND_MODE_WRAP : D2D1_EXTEND_MODE_CLAMP;
        ComPtr<ID2D1BitmapBrush1> brush;
        D2D1_BITMAP_BRUSH_PROPERTIES1 brush_props =
            D2D1::BitmapBrushProperties1(x, y, D2D1_INTERPOLATION_MODE_HIGH_QUALITY_CUBIC);
        if (FAILED(m_dc->CreateBitmapBrush(image.frames[at].bitmap.Get(), &brush_props, nullptr, &brush)))
        {
            return;
        }
        float sx = (c.o.right - c.o.left) / static_cast<float>(image.width);
        float sy = (c.o.bottom - c.o.top) / static_cast<float>(image.height);
        brush->SetTransform(D2D1::Matrix3x2F::Scale(sx, sy) * D2D1::Matrix3x2F::Translation(c.o.left, c.o.top));
        m_dc->FillRectangle(c.r, brush.Get());
    }

    // v: x of the text, baseline, width. c0 the text color, c1 the color of the lines. The layout is the one that
    // litehtml measured (make_layout), placed at the x that litehtml gave, on its baseline. Only the baseline snaps to
    // a device pixel, so the words keep their measured places.
    void Presenter::text(const Cmd& c)
    {
        auto font = m_fonts.find(c.font);
        if (font == m_fonts.end())
        {
            return;
        }
        bool blank = std::all_of(c.text.begin(), c.text.end(),
                                 [](wchar_t ch) { return ch == L' ' || ch == L'\t' || ch == L'\n' || ch == 0xA0; });
        if (!blank)
        {
            if (Layout* layout = layout_for(font->second, c.text))
            {
                m_brush->SetColor(c.c[0]);
                // Words start on whole device pixels, as every litehtml host draws them: a fractional x makes the glyphs
                // render differently each frame while a resize moves centered text.
                m_dc->DrawTextLayout(D2D1::Point2F(snap(c.v[0]), snap(c.v[1]) - layout->baseline), layout->layout.Get(),
                                     m_brush, D2D1_DRAW_TEXT_OPTIONS_NONE);
            }
        }
        for (const auto& [offset, thickness] : c.lines)
        {
            m_brush->SetColor(c.c[1]);
            float y = snap(c.v[1] + offset);
            float x = snap(c.v[0]);
            m_dc->FillRectangle(D2D1::RectF(x, y, x + c.v[2], y + std::max(thickness, 1.0f / m_scale)),
                                m_brush);
        }
    }
}  // namespace

extern "C" {

// Measures a font with DirectWrite for litehtml (render/text.rs): writes ascent, descent, line gap, x-height, underline
// position and thickness, strike position and thickness (positions positive above the baseline), and the advance of
// "0", all in CSS px. Returns 0, or -1 when the font does not measure. Any thread.
int32_t lh_dw_metrics(const uint8_t* family, size_t family_len, float size, float weight, int32_t italic, float* out)
{
    try
    {
        if (!out || size <= 0)
        {
            return -1;
        }
        FontSpec font = make_spec(family, family_len, size, weight, italic != 0, 0);
        DWRITE_FONT_METRICS m{};
        if (!face_metrics(font, &m))
        {
            return -1;
        }
        float k = size / m.designUnitsPerEm;
        out[0] = m.ascent * k;
        out[1] = m.descent * k;
        out[2] = m.lineGap * k;
        out[3] = m.xHeight * k;
        out[4] = m.underlinePosition * k;
        out[5] = m.underlineThickness * k;
        out[6] = m.strikethroughPosition * k;
        out[7] = m.strikethroughThickness * k;
        out[8] = size * 0.5f;
        ComPtr<IDWriteTextLayout> zero = make_layout(font, L"0", 1);
        if (zero)
        {
            auto parts = clusters(zero.Get());
            if (!parts.empty())
            {
                out[8] = parts[0].width;
            }
        }
        return 0;
    }
    catch (...)
    {
        return -1;
    }
}

// Measures one piece of text (a word or a space) as the presenter draws it: `edges[i]` gets the x of the cluster that
// starts at UTF-16 unit i (the others are left alone), and `width` the whole advance, letter spacing included. Returns
// 0, or -1 when DirectWrite fails. Any thread.
int32_t lh_dw_shape(const uint8_t* family, size_t family_len, float size, float weight, int32_t italic, float spacing,
                    const uint16_t* text, uint32_t len, float* edges, float* width)
{
    try
    {
        if (!edges || !width || (!text && len > 0))
        {
            return -1;
        }
        *width = 0;
        if (size <= 0 || len == 0)
        {
            edges[0] = 0;
            return 0;
        }
        FontSpec font = make_spec(family, family_len, size, weight, italic != 0, spacing);
        ComPtr<IDWriteTextLayout> layout = make_layout(font, reinterpret_cast<const wchar_t*>(text), len);
        if (!layout)
        {
            return -1;
        }
        float x = 0;
        uint32_t at = 0;
        for (const DWRITE_CLUSTER_METRICS& part : clusters(layout.Get()))
        {
            if (at < len)
            {
                edges[at] = x;
            }
            x += part.width;
            at += part.length;
        }
        *width = x;
        return 0;
    }
    catch (...)
    {
        return -1;
    }
}

// Makes a presenter for a XAML SwapChainPanel, given as its COM pointer. Returns null when Direct3D or Direct2D does
// not start, WARP included. UI thread.
void* lh_p_create(void* panel)
{
    try
    {
        auto presenter = std::make_unique<Presenter>();
        if (!presenter->init(static_cast<IUnknown*>(panel)))
        {
            return nullptr;
        }
        return presenter.release();
    }
    catch (...)
    {
        return nullptr;
    }
}

void lh_p_destroy(void* presenter)
{
    try
    {
        delete static_cast<Presenter*>(presenter);
    }
    catch (...)
    {
    }
}

int32_t lh_p_set_scene(void* presenter, const uint8_t* bytes, size_t len, int32_t reset)
{
    try
    {
        return presenter ? static_cast<Presenter*>(presenter)->set_scene(bytes, len, reset != 0) : -2;
    }
    catch (...)
    {
        return -2;
    }
}

int32_t lh_p_add_image(void* presenter, const uint8_t* bytes, size_t len)
{
    try
    {
        return presenter ? static_cast<Presenter*>(presenter)->add_image(bytes, len) : -2;
    }
    catch (...)
    {
        return -2;
    }
}

int32_t lh_p_draw(void* presenter, float top, uint32_t width, uint32_t height, float scale, uint32_t paper,
                  int32_t animate, float* next_ms)
{
    try
    {
        return presenter ? static_cast<Presenter*>(presenter)->draw(top, width, height, scale, paper, animate != 0,
                                                                     next_ms)
                         : -2;
    }
    catch (...)
    {
        return -2;
    }
}

}  // extern "C"
