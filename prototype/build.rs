use std::{env, fs, path::PathBuf};
fn main() {
    let root = PathBuf::from(env::var_os("CARGO_MANIFEST_DIR").unwrap())
        .join("../ResourceManager.App/Assets/Help");
    println!("cargo:rerun-if-changed={}", root.display());
    let mut files = fs::read_dir(root)
        .unwrap()
        .map(|f| f.unwrap().file_name().into_string().unwrap())
        .filter(|n| n.ends_with(".png"))
        .collect::<Vec<_>>();
    files.sort();
    let mut src = String::from("match name {\n");
    for name in files {
        src.push_str(&format!("{name:?} => Some(include_bytes!(concat!(env!(\"CARGO_MANIFEST_DIR\"),\"/../ResourceManager.App/Assets/Help/{name}\"))),\n"));
    }
    src.push_str("_ => None }\n");
    fs::write(
        PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("help_images.rs"),
        src,
    )
    .unwrap();
}
