fn main() {
    let library = std::env::var("REEVE_LIBRARY_DIR")
        .expect("REEVE_LIBRARY_DIR names the directory of libreeve.so");
    println!("cargo:rerun-if-env-changed=REEVE_LIBRARY_DIR");
    println!("cargo:rustc-link-search=native={library}");
    println!("cargo:rustc-link-lib=dylib=reeve");
}
