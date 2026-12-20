//! Builds litehtml (vendored upstream master, BSD-3-Clause, see NOTICE), its bundled gumbo HTML parser (Apache-2.0), the C shim of
//! `render/lite.rs` and the Direct2D presenter of the app (`shim/d2d_presenter.cpp`) into one static library.
//!
//! The `cc` crate picks the C runtime from the Rust target: `/MD` by default, `/MT` with `+crt-static`. So the C++
//! code always uses the same C runtime as the Rust core.

use std::fs;
use std::path::{Path, PathBuf};

fn main() {
    let vendor = Path::new("vendor/litehtml-next");
    let gumbo = vendor.join("src/gumbo");
    let gumbo_src = gumbo.join("src");
    println!("cargo:rerun-if-changed=vendor");
    println!("cargo:rerun-if-changed=shim");

    // Gumbo is C99.
    let mut c = cc::Build::new();
    c.files(sources(&gumbo_src, "c"))
        .include(&gumbo_src)
        .warnings(false);
    if c.get_compiler().is_like_msvc() {
        c.include(gumbo.join("visualc/include"));
    }
    c.compile("gumbo");

    // litehtml and the shim are C++17.
    let mut cpp = cc::Build::new();
    cpp.cpp(true)
        .std("c++17")
        .files(sources(&vendor.join("src"), "cpp"))
        .file("shim/litehtml_shim.cpp")
        .file("shim/d2d_presenter.cpp")
        .include(vendor.join("include"))
        .include(vendor.join("include/litehtml"))
        .include(vendor.join("src"))
        .include(&gumbo_src)
        .warnings(false);
    if cpp.get_compiler().is_like_msvc() {
        cpp.flag("/utf-8").flag("/permissive-").flag("/EHsc");
    }
    cpp.compile("litehtml");

    // The Direct2D presenter, and the DirectWrite measures of `render/text.rs`.
    for lib in ["d3d11", "dxgi", "d2d1", "dwrite"] {
        println!("cargo:rustc-link-lib=dylib={lib}");
    }
}

/// The files with extension `ext` directly in `dir`, sorted so the build is the same each time.
fn sources(dir: &Path, ext: &str) -> Vec<PathBuf> {
    let mut files: Vec<PathBuf> = fs::read_dir(dir)
        .unwrap_or_else(|e| panic!("cannot read {}: {e}", dir.display()))
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .filter(|path| path.extension().is_some_and(|e| e == ext))
        .collect();
    files.sort();
    files
}
