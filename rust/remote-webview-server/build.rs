fn main() -> Result<(), Box<dyn std::error::Error>> {
    let protoc = protoc_bin_vendored::protoc_bin_path()?;
    unsafe { std::env::set_var("PROTOC", protoc) };
    tonic_prost_build::configure()
        .build_server(true)
        .build_client(false)
        .compile_protos(
            &[
                "../../src/Protos/webview.proto",
                "../../src/Protos/agent.proto",
            ],
            &[
                "../../src/Protos",
                protoc_bin_vendored::include_path()?.to_str().unwrap(),
            ],
        )?;
    println!("cargo:rerun-if-changed=../../src/Protos/webview.proto");
    println!("cargo:rerun-if-changed=../../src/Protos/agent.proto");
    println!("cargo:rerun-if-env-changed=RAILWAY_GIT_COMMIT_SHA");
    let commit = std::env::var("RAILWAY_GIT_COMMIT_SHA")
        .ok()
        .map(|s| s.trim().to_owned())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "unknown".into());
    println!("cargo:rustc-env=RELAY_GIT_COMMIT={commit}");
    Ok(())
}
