//! Use the same pinned MinGit and Git LFS builds as the Windows desktop.
//! A grant exists only in a short-lived child environment, never a URL or repository.
use super::*;
use sha2::{Digest, Sha256};
use std::io::Write;
use std::os::windows::process::CommandExt;
use std::process::{Command, Output, Stdio};
use std::sync::OnceLock;
const PACKS: [(&str, &str); 2] = [
    (
        "MinGit-2.56.1.2-64-bit.zip",
        "e9a9cad9be796c049d2bf709aadb728d85615011675b8e0c67548bda66f30d28",
    ),
    (
        "git-lfs-windows-amd64-v3.8.1.zip",
        "5bb771c12b3dacc535e912d0270a010c209d4da2e63819c5918e3547c2defed9",
    ),
];
struct Tools {
    exe: PathBuf,
    bin: Option<PathBuf>,
}
static TOOLS: OnceLock<std::result::Result<Tools, String>> = OnceLock::new();
fn setup(h: &Hub) -> Result<Tools> {
    let folder = std::env::var_os("RM_RUST_GIT_ARCHIVES")
        .map(PathBuf::from)
        .unwrap_or(std::env::current_exe()?.with_file_name("tools"));
    let dir = h.control.join("git/2.56.1-3.8.1");
    if !folder.join(PACKS[0].0).exists() && !cfg!(feature = "embedded-git") {
        return Ok(Tools {
            exe: PathBuf::from("git.exe"),
            bin: None,
        });
    }
    let mut inventory = BTreeMap::new();
    let mut archives = Vec::new();
    for (i, (name, expected)) in PACKS.iter().enumerate() {
        #[cfg(feature = "embedded-git")]
        let data: &[u8] = if i == 0 {
            include_bytes!(env!("RM_GIT_ZIP"))
        } else {
            include_bytes!(env!("RM_LFS_ZIP"))
        };
        #[cfg(not(feature = "embedded-git"))]
        let data = fs::read(folder.join(name))?;
        if !wire::digest(&data).eq_ignore_ascii_case(expected) {
            return Err(format!("内置工具校验失败：{name}").into());
        }
        let mut archive = zip::ZipArchive::new(io::Cursor::new(data))?;
        for j in 0..archive.len() {
            let mut entry = archive.by_index(j)?;
            if entry.is_dir() {
                continue;
            }
            let path = entry.enclosed_name().ok_or("工具压缩包路径不正确")?;
            let path = if i == 0 {
                path
            } else {
                PathBuf::from("lfs").join(path.strip_prefix("git-lfs-3.8.1")?)
            };
            let mut hash = Sha256::new();
            io::copy(&mut entry, &mut hash)?;
            inventory.insert(path, (i, j, format!("{:X}", hash.finalize())));
        }
        archives.push(archive);
    }
    let valid = || -> Result<bool> {
        if !dir.exists()
            || share::tree(&dir)?
                .iter()
                .filter(|v| v["isDirectory"] != true)
                .count()
                != inventory.len()
        {
            return Ok(false);
        }
        for (path, (_, _, digest)) in &inventory {
            if share::file_hash(&dir.join(path))? != *digest {
                return Ok(false);
            }
        }
        Ok(true)
    };
    if !valid().unwrap_or(false) {
        let tmp = h.control.join("git").join(id());
        for (path, (i, j, hash)) in &inventory {
            let dest = tmp.join(path);
            fs::create_dir_all(dest.parent().unwrap())?;
            let mut file = fs::File::create_new(&dest)?;
            let mut reader = archives[*i].by_index(*j)?;
            io::copy(&mut reader, &mut file)?;
            drop(file);
            if share::file_hash(&dest)? != *hash {
                return Err("内置 Git 展开校验失败".into());
            }
        }
        if dir.exists() {
            fs::rename(
                &dir,
                h.control.join("git").join(format!("replaced-{}", id())),
            )?;
        }
        fs::rename(&tmp, &dir)?;
    }
    Ok(Tools {
        exe: dir.join("cmd/git.exe"),
        bin: Some(dir),
    })
}
fn tools(h: &Hub) -> Result<&'static Tools> {
    TOOLS
        .get_or_init(|| setup(h).map_err(|e| e.to_string()))
        .as_ref()
        .map_err(|e| e.clone().into())
}
pub fn embedded_bin(h: &Hub) -> Result<Option<PathBuf>> {
    Ok(tools(h)?.bin.clone())
}
pub fn runtime(h: &Hub) -> V {
    let cached = h.active("git-runtime");
    if !cached.is_null() {
        return cached;
    }
    let runtime=(||->Result<V>{
        let git=Repo::local(h,h.control.clone());
        let version=git.run(&["--version"])?;
        let lfs=git.run(&["lfs","version"])?;
        if !version.starts_with("git version ")||!lfs.starts_with("git-lfs/"){return Err("内置 Git 工具不可用".into())}
        Ok(json!({"source":if tools(h)?.bin.is_some(){"bundled"}else{"system"},"stage":"ready","gitVersion":version,"lfsVersion":lfs}))
    })().unwrap_or_else(|e|json!({"stage":"failed","lastError":e.to_string()}));
    h.set_active("git-runtime", runtime.clone());
    runtime
}
pub struct Repo<'a> {
    pub h: &'a Hub,
    pub path: PathBuf,
    pub remote: String,
    pub url: String,
    secret: Option<String>,
    pub cancel: Option<String>,
}
impl<'a> Repo<'a> {
    pub fn local(h: &'a Hub, path: PathBuf) -> Self {
        Self {
            h,
            path,
            remote: String::new(),
            url: String::new(),
            secret: None,
            cancel: None,
        }
    }
    pub fn auth(&mut self, b: &V, project: &str) -> Result<()> {
        let grant = workspace::request(
            self.h,
            b,
            "POST",
            &format!("projects/{project}/access"),
            V::Null,
        )?;
        self.secret = Some(arg(&grant, "password")?.to_owned());
        Ok(())
    }
    fn output(&self, args: &[&str]) -> Result<Output> {
        let app = tools(self.h)?;
        let mut cmd = Command::new(&app.exe);
        cmd.args(args)
            .current_dir(&self.path)
            .creation_flags(0x08000000)
            .stdin(Stdio::null());
        for (key, _) in std::env::vars_os() {
            let k = key.to_string_lossy().to_uppercase();
            if k.starts_with("GIT_")
                || k.starts_with("GCM_")
                || matches!(k.as_str(), "SSH_ASKPASS" | "RM_SERVER_SIGNING_KEY")
            {
                cmd.env_remove(key);
            }
        }
        if let Some(dir) = &app.bin {
            let paths = [
                dir.join("cmd"),
                dir.join("lfs"),
                dir.join("ucrt64/bin"),
                dir.join("usr/bin"),
            ];
            cmd.env(
                "PATH",
                std::env::join_paths(paths.into_iter().chain(std::env::split_paths(
                    &std::env::var_os("PATH").unwrap_or_default(),
                )))?,
            );
            cmd.env("GIT_CONFIG_NOSYSTEM", "1");
        }
        cmd.env("GIT_TERMINAL_PROMPT", "0")
            .env("GCM_INTERACTIVE", "never")
            .env("GIT_OPTIONAL_LOCKS", "0")
            .env("LC_ALL", "C");
        let mut set = vec![("core.hooksPath".to_owned(), "NUL".to_owned())];
        for (k, v) in [
            ("credential.helper", ""),
            ("protocol.allow", "never"),
            ("protocol.http.allow", "always"),
            ("protocol.https.allow", "always"),
            ("http.followRedirects", "false"),
            ("http.proxy", ""),
            ("http.sslBackend", "schannel"),
            ("core.quotepath", "false"),
            ("filter.lfs.process", "git-lfs filter-process"),
            ("filter.lfs.clean", "git-lfs clean -- %f"),
            ("filter.lfs.smudge", "git-lfs smudge -- %f"),
            ("filter.lfs.required", "true"),
            ("lfs.locksverify", "false"),
            ("lfs.basictransfersonly", "true"),
            ("lfs.transfer.maxretries", "2"),
        ] {
            set.push((k.to_string(), v.to_string()));
        }
        if !self.url.is_empty() {
            let host = url::Url::parse(&self.url)?
                .host_str()
                .ok_or("无效远端")?
                .to_string();
            cmd.env("NO_PROXY", host);
            set.push(("lfs.url".into(), format!("{}/info/lfs", self.url)));
            set.push(("lfs.pushurl".into(), format!("{}/info/lfs", self.url)));
        }
        if let Some(pw) = &self.secret {
            let basic = wire::b64(format!("{}:{pw}", self.h.device()));
            set.push((
                format!("http.{}.extraHeader", self.url),
                format!("Authorization: Basic {basic}"),
            ));
        }
        if args.contains(&"commit") {
            let name = self
                .run(&["config", "--get", "user.name"])
                .unwrap_or_default();
            let email = self
                .run(&["config", "--get", "user.email"])
                .unwrap_or_default();
            if name.is_empty() {
                let nick = self.h.settings();
                for key in ["GIT_AUTHOR_NAME", "GIT_COMMITTER_NAME"] {
                    cmd.env(key, text(&nick["nickname"]));
                }
            }
            if email.is_empty() {
                for key in ["GIT_AUTHOR_EMAIL", "GIT_COMMITTER_EMAIL"] {
                    cmd.env(key, format!("{}@workspace.local", self.h.device()));
                }
            }
        }
        cmd.env("GIT_CONFIG_COUNT", set.len().to_string());
        for (i, (k, v)) in set.iter().enumerate() {
            cmd.env(format!("GIT_CONFIG_KEY_{i}"), k)
                .env(format!("GIT_CONFIG_VALUE_{i}"), v);
        }
        // Mutating local commands such as commit/merge finish atomically. A cancel
        // during network I/O applies only to the child process tree this request owns.
        let network = matches!(args.first(), Some(&"clone" | &"fetch" | &"push"))
            || args.first() == Some(&"lfs")
                && matches!(args.get(1), Some(&"fetch" | &"push" | &"pull"));
        if let Some(key) = &self.cancel
            && network
        {
            let canceled = || {
                self.h.quitting.load(Ordering::Acquire)
                    || self.h.active(&format!("cancel-git:{key}")) == true
            };
            if canceled() {
                return Err("操作已取消".into());
            }
            let job = process::OwnedJob::create()?;
            let child = cmd.stdout(Stdio::piped()).stderr(Stdio::piped()).spawn()?;
            if job.add(&child).is_err() {
                return Ok(child.wait_with_output()?);
            }
            let (tx, rx) = std::sync::mpsc::channel();
            std::thread::spawn(move || {
                let _ = tx.send(child.wait_with_output());
            });
            loop {
                match rx.recv_timeout(Duration::from_millis(75)) {
                    Ok(output) => return Ok(output?),
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) if canceled() => {
                        job.cancel();
                        let _ = rx.recv_timeout(Duration::from_secs(5));
                        return Err("操作已取消，请刷新确认本地与服务器状态".into());
                    }
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {}
                    Err(_) => return Err("Git 进程意外退出".into()),
                }
            }
        }
        Ok(cmd.output()?)
    }
    pub fn run(&self, args: &[&str]) -> Result<String> {
        let result = self.output(args)?;
        if result.status.success() {
            return Ok(String::from_utf8(result.stdout)?
                .trim_end_matches(['\r', '\n'])
                .to_owned());
        }
        let mut msg = String::from_utf8_lossy(&result.stderr).to_string();
        if let Some(pw) = &self.secret {
            msg = msg
                .replace(&wire::b64(format!("{}:{pw}", self.h.device())), "***")
                .replace(pw, "***");
        }
        Err(format!(
            "Git {}：{}",
            args.first().unwrap_or(&""),
            msg.trim().chars().take(1200).collect::<String>()
        )
        .into())
    }
    pub fn ensure_root(&self) -> Result<()> {
        plain(&self.path.join(".git"))?;
        let top = self.run(&["rev-parse", "--show-toplevel"])?;
        if fs::canonicalize(top)? != self.path.canonicalize()? {
            return Err("请选择 Git 工作区根目录".into());
        }
        Ok(())
    }
    pub fn check(&self) -> Result<()> {
        self.ensure_root()?;
        if self.run(&["remote", "get-url", "--all", &self.remote])? != self.url
            || self.run(&["remote", "get-url", "--push", "--all", &self.remote])? != self.url
        {
            return Err("远端地址与登记的项目不匹配".into());
        }
        Ok(())
    }
    pub fn status(&self) -> Result<V> {
        let branch = self
            .run(&["symbolic-ref", "--short", "-q", "HEAD"])
            .unwrap_or_default();
        let head = self
            .run(&["rev-parse", "--verify", "HEAD"])
            .unwrap_or_default();
        let reference = format!("refs/remotes/{}/{}", self.remote, branch);
        let remote = if !branch.is_empty() {
            self.run(&["rev-parse", "--verify", &reference]).ok()
        } else {
            None
        };
        let (mut ahead, mut behind) = (0, 0);
        if !head.is_empty() {
            if let Some(r) = &remote {
                let stats = self.run(&[
                    "rev-list",
                    "--left-right",
                    "--count",
                    &format!("{head}...{r}"),
                ])?;
                let pair = stats
                    .split_whitespace()
                    .map(str::parse::<u32>)
                    .collect::<std::result::Result<Vec<_>, _>>()?;
                if pair.len() == 2 {
                    ahead = pair[0];
                    behind = pair[1];
                }
            } else {
                ahead = 1;
            }
        }
        let changes = self.run(&[
            "status",
            "--porcelain=v1",
            "-z",
            "--no-renames",
            "--untracked-files=all",
        ])?;
        let mut files = Vec::new();
        let gd = PathBuf::from(self.run(&["rev-parse", "--absolute-git-dir"])?);
        let mut busy = [
            "MERGE_HEAD",
            "CHERRY_PICK_HEAD",
            "REVERT_HEAD",
            "rebase-apply",
            "rebase-merge",
            "sequencer",
            "BISECT_LOG",
            "index.lock",
        ]
        .iter()
        .any(|p| gd.join(p).exists());
        for s in changes.split('\0').filter(|s| s.len() >= 4) {
            let code = &s[..2];
            let path = &s[3..];
            let conflict = code.contains('U') || matches!(code, "AA" | "DD");
            busy |= conflict;
            let label = if conflict {
                "冲突"
            } else if code == "??" || code.contains('A') {
                "新增"
            } else if code.contains('D') {
                "删除"
            } else {
                "修改"
            };
            files.push(json!({"path":path,"code":code,"state":label,"conflict":conflict}));
        }
        let diverged = ahead > 0 && behind > 0;
        let summary = if busy {
            "未完成合并或变基".into()
        } else if diverged {
            format!("已分叉，领先 {ahead}，落后 {behind}")
        } else if branch.is_empty() {
            "分离的 HEAD".into()
        } else if head.is_empty() {
            "暂无提交".into()
        } else if remote.is_none() {
            "尚无远程记录".into()
        } else if ahead > 0 {
            format!("领先 {ahead} 次提交")
        } else if behind > 0 {
            format!("落后 {behind} 次提交")
        } else {
            "提交一致".into()
        };
        Ok(
            json!({"path":self.path,"remote":self.remote,"branch":branch,"head":head,"remoteHead":remote,"ahead":ahead,"behind":behind,
            "diverged":diverged,"clean":files.is_empty()&&!busy,"inProgress":busy,"summary":summary,"files":files,"total":files.len()}),
        )
    }
    pub fn commit(&self, st: &V, a: &V) -> Result<()> {
        let list = a["files"].as_array().ok_or("需要选择文件")?;
        if list.is_empty() {
            return Err("请选择变更文件".into());
        }
        let mut names = vec![];
        let mut new = vec![];
        for item in list {
            let p = text(item);
            if p.is_empty() || p.contains('\0') || p.starts_with('/') || p.starts_with('\\') {
                return Err("需要相对路径".into());
            }
            let row = st["files"]
                .as_array()
                .unwrap()
                .iter()
                .find(|v| v["path"] == p)
                .ok_or("文件状态已变化，请刷新")?;
            let code = text(&row["code"]);
            if self.path.join(relative(p)?).is_dir() || p.ends_with('/') {
                return Err("不能提交整个目录或子模块".into());
            }
            if code == "??" {
                new.push(p);
            } else if !code.contains(' ') {
                return Err(format!("已有部分暂存的改动：{p}").into());
            }
            names.push(p);
        }
        let spec = self.h.root.join("cache").join(format!("{}.paths", id()));
        let result = (|| -> Result<()> {
            let flag = format!("--pathspec-from-file={}", spec.display());
            let write = |values: Vec<&str>| -> Result<()> {
                let mut f = fs::File::create(&spec)?;
                for name in values {
                    f.write_all(name.as_bytes())?;
                    f.write_all(&[0])?;
                }
                Ok(())
            };
            if !new.is_empty() {
                write(new)?;
                self.run(&[
                    "--literal-pathspecs",
                    "add",
                    "--intent-to-add",
                    &flag,
                    "--pathspec-file-nul",
                ])?;
            }
            write(names)?;
            self.run(&[
                "--literal-pathspecs",
                "commit",
                "--only",
                "-m",
                arg(a, "message")?,
                &flag,
                "--pathspec-file-nul",
            ])?;
            Ok(())
        })();
        let _ = fs::remove_file(spec);
        result
    }
}
pub fn templates(path: &Path) -> Result<()> {
    let mut ignore = String::from(
        ".vs/\n.idea/\n*.user\n*.suo\n*.log\n.env\n.env.*\n!.env.example\n*.pfx\n*.keystore\n",
    );
    if path.join("Assets").is_dir() && path.join("ProjectSettings").is_dir() {
        ignore.push_str("/[Ll]ibrary/\n/[Tt]emp/\n/[Bb]uild/\n/[Bb]uilds/\n/[Ll]ogs/\n/[Uu]ser[Ss]ettings/\n/[Mm]emoryCaptures/\n/*.csproj\n/*.sln\n");
    }
    if path.join("package.json").exists() {
        ignore.push_str("node_modules/\ndist/\n.next/\n");
    }
    if fs::read_dir(path)?.flatten().any(|f| {
        f.path()
            .extension()
            .is_some_and(|v| v == "csproj" || v == "sln")
    }) {
        ignore.push_str("[Bb]in/\n[Oo]bj/\n");
    }
    let lfs = [
        "fbx",
        "psd",
        "psb",
        "blend",
        "glb",
        "tif",
        "tiff",
        "tga",
        "exr",
        "wav",
        "mp4",
        "mov",
        "unitypackage",
    ]
    .iter()
    .map(|e| format!("*.{e} filter=lfs diff=lfs merge=lfs -text\n"))
    .collect::<String>();
    for (file, body) in [(".gitignore", ignore), (".gitattributes", lfs)] {
        let p = path.join(file);
        if !p.try_exists()? {
            fs::File::create_new(p)?.write_all(body.as_bytes())?;
        }
    }
    Ok(())
}
