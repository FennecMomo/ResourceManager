//! Interoperability with PeerProof and WorkspaceProtocol in the desktop and server.
use super::*;
use base64::{Engine as _, engine::general_purpose::STANDARD};
use p256::ecdsa::{
    Signature, SigningKey, VerifyingKey,
    signature::{Signer, Verifier},
};
use p256::pkcs8::{DecodePrivateKey, DecodePublicKey, EncodePrivateKey, EncodePublicKey};
use sha2::{Digest, Sha256};
use std::sync::OnceLock;
use ureq::{
    Agent, Body,
    http::{Request, Response},
};
pub const CAPABILITY: &str = "signed-device-v1";
pub fn b64(b: impl AsRef<[u8]>) -> String {
    STANDARD.encode(b)
}
pub fn un64(b: &str) -> Result<Vec<u8>> {
    Ok(STANDARD.decode(b)?)
}
pub fn digest(b: impl AsRef<[u8]>) -> String {
    format!("{:X}", Sha256::digest(b))
}
pub fn nonce() -> String {
    let mut bytes = [0u8; 24];
    getrandom::fill(&mut bytes).expect("OS entropy");
    bytes.iter().map(|x| format!("{x:02X}")).collect()
}
pub fn protect(bytes: &[u8], encode: bool) -> Result<Vec<u8>> {
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::{Foundation::LocalFree, Security::Cryptography::*};
    let src = CRYPT_INTEGER_BLOB {
        cbData: bytes.len().try_into()?,
        pbData: bytes.as_ptr().cast_mut(),
    };
    let mut out = CRYPT_INTEGER_BLOB::default();
    unsafe {
        let ok = if encode {
            CryptProtectData(
                &src,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        } else {
            CryptUnprotectData(
                &src,
                null_mut(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        };
        if ok == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let result = if out.cbData == 0 {
            Vec::new()
        } else {
            std::slice::from_raw_parts(out.pbData, out.cbData as usize).to_vec()
        };
        LocalFree(out.pbData.cast());
        Ok(result)
    }
}
pub struct Identity {
    pub device: String,
    pub public: String,
    key: SigningKey,
}
impl Identity {
    pub fn open(store: &Store, device: String) -> Result<Self> {
        let saved = store.get("identity");
        let key = if saved.is_null() {
            let key = SigningKey::random(&mut p256::elliptic_curve::rand_core::OsRng);
            let raw = key.to_pkcs8_der()?;
            store.put(
                "identity",
                json!({"id":device,"data":b64(protect(raw.as_bytes(),true)?)}),
            )?;
            key
        } else {
            if saved["id"] != device {
                return Err("本机设备身份与资料目录不一致".into());
            }
            SigningKey::from_pkcs8_der(&protect(&un64(text(&saved["data"]))?, false)?)?
        };
        Ok(Self {
            device,
            public: b64(key.verifying_key().to_public_key_der()?.as_bytes()),
            key,
        })
    }
    pub fn sign(&self, bytes: &[u8]) -> String {
        let sig: Signature = self.key.sign(bytes);
        b64(sig.to_bytes())
    }
}
pub fn verify(public: &str, signature: &str, bytes: &[u8]) -> Result<()> {
    if public.len() > 256 || signature.len() > 256 {
        return Err("无效的设备签名".into());
    }
    let key = VerifyingKey::from_public_key_der(&un64(public)?)?;
    key.verify(bytes, &Signature::from_slice(&un64(signature)?)?)?;
    Ok(())
}
// System.Text.Json uses JavaScriptEncoder.Default for strings. Object property order
// is part of the established hello and workspace registration payload.
fn quote(s: &str) -> String {
    use std::fmt::Write;
    let mut out = String::from("\"");
    for n in s.encode_utf16() {
        match n {
            8 => out.push_str("\\b"),
            9 => out.push_str("\\t"),
            10 => out.push_str("\\n"),
            12 => out.push_str("\\f"),
            13 => out.push_str("\\r"),
            92 => out.push_str("\\\\"),
            34 | 38 | 39 | 43 | 60 | 62 | 96 => write!(out, "\\u{n:04X}").unwrap(),
            32..=126 => out.push(n as u8 as char),
            _ => write!(out, "\\u{n:04X}").unwrap(),
        }
    }
    out.push('"');
    out
}
pub fn dotnet(v: &V) -> String {
    match v {
        V::Array(arr) => format!("[{}]", arr.iter().map(dotnet).collect::<Vec<_>>().join(",")),
        V::Object(map) => format!(
            "{{{}}}",
            map.iter()
                .map(|(k, v)| format!("{}:{}", quote(k), dotnet(v)))
                .collect::<Vec<_>>()
                .join(",")
        ),
        V::String(s) => quote(s),
        _ => v.to_string(),
    }
}
pub fn payload(fields: &[&str]) -> Vec<u8> {
    dotnet(&json!(fields)).into_bytes()
}
pub fn escape(s: &str) -> String {
    s.bytes()
        .map(|c| {
            if c.is_ascii_alphanumeric() || b"-_.~".contains(&c) {
                (c as char).to_string()
            } else {
                format!("%{c:02X}")
            }
        })
        .collect()
}
pub fn normalize(address: &str) -> Result<String> {
    let url = url::Url::parse(address.trim())?;
    let safe = match url.host() {
        Some(url::Host::Ipv4(i)) => i.is_private() || i.is_loopback(),
        Some(url::Host::Ipv6(i)) => i.is_loopback(),
        Some(url::Host::Domain(n)) => n.eq_ignore_ascii_case("localhost"),
        _ => false,
    };
    if !(url.scheme() == "https" || url.scheme() == "http" && safe)
        || url.path() != "/"
        || url.host().is_none()
        || url.password().is_some()
        || !url.username().is_empty()
        || url.query().is_some()
        || url.fragment().is_some()
        || url.port() == Some(0)
    {
        return Err("请输入服务器根地址，公网必须使用 HTTPS".into());
    }
    Ok(url.origin().ascii_serialization())
}
pub fn agent() -> &'static Agent {
    static HTTP: OnceLock<Agent> = OnceLock::new();
    HTTP.get_or_init(|| {
        use ureq::tls::{RootCerts, TlsConfig, TlsProvider};
        Agent::config_builder()
            .proxy(None)
            .max_redirects(0)
            .http_status_as_error(false)
            .timeout_connect(Some(Duration::from_secs(5)))
            .timeout_recv_response(Some(Duration::from_secs(40)))
            .timeout_recv_body(Some(Duration::from_secs(45)))
            .tls_config(
                TlsConfig::builder()
                    .provider(TlsProvider::NativeTls)
                    .root_certs(RootCerts::PlatformVerifier)
                    .build(),
            )
            .build()
            .new_agent()
    })
}
pub type Reply = Response<Body>;
pub fn send(method: &str, url: &str, headers: &[(&str, String)], data: &[u8]) -> Result<Reply> {
    let mut req = Request::builder().method(method).uri(url);
    for (k, v) in headers {
        req = req.header(*k, v);
    }
    Ok(agent().run(req.body(data)?)?)
}
pub fn check(response: Reply) -> Result<Reply> {
    let status = response.status();
    if !status.is_success() {
        let mut body = response.into_body();
        let msg = body
            .with_config()
            .limit(65536)
            .read_to_string()
            .unwrap_or_default();
        let v: V = serde_json::from_str(&msg).unwrap_or_default();
        let detail =
            v["error"]
                .as_str()
                .or(v["message"].as_str())
                .unwrap_or(match status.as_u16() {
                    401 => "身份验证失败或会话已过期",
                    403 => "当前设备没有此权限",
                    404 => "找不到资源或接口",
                    409 => "版本或身份冲突，请刷新后重试",
                    _ => "请求未成功",
                });
        return Err(format!(
            "HTTP {} · {}",
            status.as_u16(),
            detail.chars().take(240).collect::<String>()
        )
        .into());
    }
    Ok(response)
}
pub fn body(response: Reply, max: u64) -> Result<Vec<u8>> {
    Ok(check(response)?
        .into_body()
        .with_config()
        .limit(max)
        .read_to_vec()?)
}
pub fn json_response(response: Reply) -> Result<V> {
    let data = body(response, 64 * 1024 * 1024)?;
    if data.is_empty() {
        return Ok(V::Null);
    }
    Ok(serde_json::from_slice(&data)?)
}
pub fn json_call(method: &str, url: &str, headers: &[(&str, String)], v: &V) -> Result<V> {
    let data = if v.is_null() {
        vec![]
    } else {
        serde_json::to_vec(v)?
    };
    let mut h = headers.to_owned();
    if !data.is_empty() {
        h.push(("Content-Type", "application/json".to_string()));
    }
    json_response(send(method, url, &h, &data)?)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn json_escaping() {
        assert_eq!(
            dotnet(&json!({"nickname":"A+中文\"😀","avatar":null})),
            r#"{"nickname":"A\u002B\u4E2D\u6587\u0022\uD83D\uDE00","avatar":null}"#
        )
    }
    #[test]
    fn address_scope() {
        for good in [
            "http://127.0.0.1:1234",
            "https://example.org",
            "http://192.168.1.2",
        ] {
            assert!(normalize(good).is_ok());
        }
        for bad in [
            "http://example.org",
            "https://user:secret@site",
            "http://192.168.0.1/a",
        ] {
            assert!(normalize(bad).is_err());
        }
    }
}
