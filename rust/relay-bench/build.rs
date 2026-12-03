fn main() -> Result<(), Box<dyn std::error::Error>> {
    let protoc = protoc_bin_vendored::protoc_bin_path()?;
    // SAFETY: build script runs single-threaded before invoking prost/tonic.
    unsafe {
        std::env::set_var("PROTOC", protoc);
    }
    let proto_root = std::path::Path::new("../../src/Protos");
    tonic_prost_build::configure()
        .build_server(false)
        .build_client(true)
        .compile_protos(&[proto_root.join("webview.proto")], &[proto_root.to_path_buf()])?;
    println!("cargo:rerun-if-changed=../../src/Protos/webview.proto");
    Ok(())
}
