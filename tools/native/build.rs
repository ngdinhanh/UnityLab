use std::env;
use std::fs;
use std::path::PathBuf;

fn main() {
    println!("cargo:rerun-if-env-changed=UNITYLAB_UPDATE_PUBKEY_B64");

    let default_upd_pk = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEG3r3TqLppq80vEIVe6bbjxbiFkbzK286uMo2QdxRT4RfwhKP9wItvUNcqypo2GN0HbFTq5NQLYVKLctI/3Amkg==";
    let upd_pubkey_b64 = env::var("UNITYLAB_UPDATE_PUBKEY_B64")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| default_upd_pk.to_string());

    let out_dir = PathBuf::from(env::var("OUT_DIR").unwrap());
    let cfg_code = format!(
        "#[allow(dead_code)]\n\
         pub const UPDATE_PUBKEY_B64: &str = {upd_pubkey_b64:?};\n"
    );
    fs::write(out_dir.join("build_cfg.rs"), cfg_code).unwrap();
}
