use std::{env, fs, path::PathBuf};
mod windows_resources;
fn main() {
    println!("cargo:rerun-if-changed=windows_resources.rs");
    println!("cargo:rerun-if-changed=../ResourceManager.App/Assets/ResourceManager.ico");
    if env::var("TARGET").unwrap() == "x86_64-pc-windows-gnu" {
        windows_resources::build(
            &PathBuf::from(env::var_os("OUT_DIR").unwrap()),
            [
                env!("CARGO_PKG_VERSION_MAJOR").parse().unwrap(),
                env!("CARGO_PKG_VERSION_MINOR").parse().unwrap(),
                env!("CARGO_PKG_VERSION_PATCH").parse().unwrap(),
                0,
            ],
        );
    }
    println!("cargo:rerun-if-env-changed=RM_RUST_GIT_ARCHIVES");
    if env::var_os("CARGO_FEATURE_EMBEDDED_GIT").is_some() {
        let dir = env::var_os("RM_RUST_GIT_ARCHIVES")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from("../.tools/windows-git"));
        for (key, name) in [
            ("RM_GIT_ZIP", "MinGit-2.56.1.2-64-bit.zip"),
            ("RM_LFS_ZIP", "git-lfs-windows-amd64-v3.8.1.zip"),
        ] {
            let path = dir
                .join(name)
                .canonicalize()
                .expect("Pinned Git archive not found");
            println!("cargo:rustc-env={key}={}", path.display());
            println!("cargo:rerun-if-changed={}", path.display());
        }
    }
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
