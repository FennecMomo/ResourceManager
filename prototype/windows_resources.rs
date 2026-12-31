//! GNU Windows resource object using the toolchain assembler (doesn't require rc.exe).
use std::{fmt::Write, fs, path::Path, process::Command};

fn utf16(s: &str) -> Vec<u8> {
    s.encode_utf16()
        .chain([0])
        .flat_map(u16::to_le_bytes)
        .collect()
}
fn align(bytes: &mut Vec<u8>) {
    while !bytes.len().is_multiple_of(4) {
        bytes.push(0)
    }
}
fn field(name: &str, string: bool, data: &[u8], children: &[Vec<u8>]) -> Vec<u8> {
    let size = data.len() / if string { 2 } else { 1 };
    let mut out = vec![0; 2];
    out.extend((size as u16).to_le_bytes());
    out.extend((string as u16).to_le_bytes());
    out.extend(utf16(name));
    align(&mut out);
    out.extend(data);
    for child in children {
        align(&mut out);
        out.extend(child)
    }
    let len = out.len() as u16;
    out[..2].copy_from_slice(&len.to_le_bytes());
    out
}
fn version(values: [u16; 4]) -> Vec<u8> {
    let [major, minor, patch, rev] = values;
    let hi = (major as u32) << 16 | minor as u32;
    let lo = (patch as u32) << 16 | rev as u32;
    let fixed = [
        0xfeef04bd, 0x10000, hi, lo, hi, lo, 63, 0, 0x40004, 1, 0, 0, 0,
    ]
    .into_iter()
    .flat_map(u32::to_le_bytes)
    .collect::<Vec<_>>();
    let version = format!("{major}.{minor}.{patch}.{rev}");
    let pairs = [
        ("CompanyName", "慕沐"),
        ("FileDescription", "资源管理器 · Rust 独立试用"),
        ("ProductName", "ResourceManager"),
        ("FileVersion", &version),
        ("ProductVersion", &version),
        ("InternalName", "ResourceManager.Rust"),
        ("OriginalFilename", "RM-Gallery.exe"),
    ];
    let strings = pairs.map(|(name, text)| field(name, true, &utf16(text), &[]));
    let table = field("040904B0", true, &[], &strings);
    let string = field("StringFileInfo", true, &[], &[table]);
    let vars = field(
        "VarFileInfo",
        true,
        &[],
        &[field("Translation", false, &[9, 4, 176, 4], &[])],
    );
    field("VS_VERSION_INFO", false, &fixed, &[string, vars])
}
pub fn build(path: &Path, ver: [u16; 4]) {
    let ico = include_bytes!("../ResourceManager.App/Assets/ResourceManager.ico");
    let n = u16::from_le_bytes([ico[4], ico[5]]) as usize;
    let mut group = ico[..6].to_vec();
    let mut images = vec![];
    for i in 0..n {
        let start = 6 + i * 16;
        let ent = &ico[start..start + 16];
        let len = u32::from_le_bytes(ent[8..12].try_into().unwrap()) as usize;
        let offset = u32::from_le_bytes(ent[12..].try_into().unwrap()) as usize;
        images.push(ico[offset..offset + len].to_vec());
        group.extend(&ent[..12]);
        group.extend(((i + 1) as u16).to_le_bytes());
    }
    let types = [(3, images), (14, vec![group]), (16, vec![version(ver)])];
    let header = |n| format!(".long 0,0,0\n.short 0,{n}\n");
    let mut asm = String::from(".section .rsrc,\"dr\"\nbase:\n");
    asm += &header(types.len());
    for (t, _) in &types {
        writeln!(asm, ".long {t},0x80000000+(type{t}-base)").unwrap();
    }
    for (t, data) in &types {
        writeln!(asm, "type{t}:").unwrap();
        asm += &header(data.len());
        for i in 1..=data.len() {
            writeln!(asm, ".long {i},0x80000000+(lang{t}_{i}-base)").unwrap();
        }
        for (i, bytes) in data.iter().enumerate() {
            let key = format!("{t}_{}", i + 1);
            writeln!(asm,"lang{key}:\n{}.long 1033,entry{key}-base\nentry{key}:\n.rva data{key}\n.long {},0,0\ndata{key}:",header(1),bytes.len()).unwrap();
            for row in bytes.chunks(64) {
                writeln!(
                    asm,
                    ".byte {}",
                    row.iter()
                        .map(|b| b.to_string())
                        .collect::<Vec<_>>()
                        .join(",")
                )
                .unwrap();
            }
            asm += ".balign 4\n";
        }
    }
    let src = path.join("rm.s");
    let obj = path.join("rm.o");
    fs::write(&src, asm).unwrap();
    let status = Command::new("as.exe")
        .arg("--64")
        .arg("-o")
        .arg(&obj)
        .arg(&src)
        .status()
        .expect("as.exe (MinGW binutils)");
    assert!(status.success());
    println!("cargo:rustc-link-arg={}", obj.display());
}
