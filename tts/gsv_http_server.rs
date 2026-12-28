use clap::Parser;
use gpt_sovits_onnx_rs::*;
use hound::WavSpec;
use serde::Deserialize;
use std::io::{Cursor, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Instant;

#[derive(Parser, Debug)]
struct Args {
    #[arg(long)]
    model_path: PathBuf,
    #[arg(long)]
    ref_audio: PathBuf,
    #[arg(long)]
    ref_text: String,
    #[arg(long, default_value = "auto")]
    ref_lang: String,
    #[arg(long, default_value = "127.0.0.1")]
    host: String,
    #[arg(long, default_value = "18765")]
    port: u16,
    #[arg(long, default_value = "8")]
    block_tokens: usize,
}

#[derive(Deserialize)]
struct TtsRequest {
    text: String,
    #[serde(default)]
    lang: Option<String>,
}

struct AppState {
    model: Mutex<Option<TTSModel>>,
    infer: Mutex<Option<InferParams>>,
    ready: AtomicBool,
    error: Mutex<Option<String>>,
    generation: AtomicU64,
    block_tokens: usize,
}

fn parse_lang(s: &str) -> LangId {
    match s.trim().to_ascii_lowercase().as_str() {
        "ja" | "jp" | "japanese" => LangId::Japanese,
        "yue" | "cantonese" => LangId::AutoYue,
        _ => LangId::Auto,
    }
}

fn encode_wav_pcm16(spec: WavSpec, samples: &[f32]) -> Vec<u8> {
    let mut buf = Cursor::new(Vec::with_capacity(44 + samples.len() * 2));
    let out_spec = WavSpec {
        channels: 1,
        sample_rate: spec.sample_rate,
        bits_per_sample: 16,
        sample_format: hound::SampleFormat::Int,
    };
    if let Ok(mut writer) = hound::WavWriter::new(&mut buf, out_spec) {
        for &s in samples {
            let clamped = s.clamp(-1.0, 1.0);
            let _ = writer.write_sample((clamped * 32767.0) as i16);
        }
        let _ = writer.finalize();
    }
    buf.into_inner()
}

fn write_response(stream: &mut TcpStream, status: &str, content_type: &str, body: &[u8]) {
    let hdr = format!(
        "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    let _ = stream.write_all(hdr.as_bytes());
    let _ = stream.write_all(body);
    let _ = stream.flush();
}

fn handle_client(mut stream: TcpStream, state: Arc<AppState>) {
    let _ = stream.set_read_timeout(Some(std::time::Duration::from_secs(5)));
    let _ = stream.set_write_timeout(Some(std::time::Duration::from_secs(60)));

    let mut hdr_buf = Vec::with_capacity(1024);
    let mut byte = [0u8; 1];
    let mut matched = 0;
    while hdr_buf.len() < 8192 {
        match stream.read(&mut byte) {
            Ok(0) | Err(_) => return,
            Ok(_) => {
                let b = byte[0];
                hdr_buf.push(b);
                if (matched == 0 || matched == 2) && b == b'\r' {
                    matched += 1;
                } else if (matched == 1 || matched == 3) && b == b'\n' {
                    matched += 1;
                } else if b == b'\r' {
                    matched = 1;
                } else {
                    matched = 0;
                }
                if matched == 4 {
                    break;
                }
            }
        }
    }

    let hdr_str = String::from_utf8_lossy(&hdr_buf);
    let mut lines = hdr_str.split("\r\n");
    let first = match lines.next() {
        Some(l) => l,
        None => return,
    };
    let parts: Vec<&str> = first.split_whitespace().collect();
    if parts.len() < 2 {
        return;
    }
    let method = parts[0];
    let path = parts[1].split('?').next().unwrap_or("/");

    let mut content_len: usize = 0;
    for line in lines {
        if let Some(rest) = line
            .strip_prefix("Content-Length:")
            .or_else(|| line.strip_prefix("content-length:"))
        {
            if let Ok(n) = rest.trim().parse::<usize>() {
                content_len = n;
            }
        }
    }

    let mut body = vec![0u8; content_len.min(1024 * 1024)];
    if content_len > 0 && content_len <= 1024 * 1024 {
        if stream.read_exact(&mut body).is_err() {
            return;
        }
    }

    if method == "GET" && path == "/health" {
        let ready = state.ready.load(Ordering::SeqCst);
        let err = state.error.lock().unwrap().clone();
        let json = serde_json::json!({
            "ok": true,
            "ready": ready,
            "error": err,
            "engine": "gpt-sovits-onnx-rs"
        })
        .to_string();
        write_response(
            &mut stream,
            "200 OK",
            "application/json; charset=utf-8",
            json.as_bytes(),
        );
        return;
    }

    if method == "POST" && path == "/cancel" {
        let g = state.generation.fetch_add(1, Ordering::SeqCst) + 1;
        let json = serde_json::json!({"ok": true, "gen": g}).to_string();
        write_response(
            &mut stream,
            "200 OK",
            "application/json; charset=utf-8",
            json.as_bytes(),
        );
        return;
    }

    if method == "POST" && path == "/tts" {
        if !state.ready.load(Ordering::SeqCst) {
            let err = state
                .error
                .lock()
                .unwrap()
                .clone()
                .unwrap_or_else(|| "Model is still loading".to_string());
            let json = serde_json::json!({"ok": false, "error": err}).to_string();
            write_response(
                &mut stream,
                "503 Service Unavailable",
                "application/json; charset=utf-8",
                json.as_bytes(),
            );
            return;
        }

        let req: TtsRequest = match serde_json::from_slice(&body) {
            Ok(r) => r,
            Err(e) => {
                let json = serde_json::json!({"ok": false, "error": format!("bad json: {e}")})
                    .to_string();
                write_response(
                    &mut stream,
                    "400 Bad Request",
                    "application/json; charset=utf-8",
                    json.as_bytes(),
                );
                return;
            }
        };
        let text = req.text.trim().to_string();
        if text.is_empty() {
            let json = serde_json::json!({"ok": false, "error": "empty text"}).to_string();
            write_response(
                &mut stream,
                "400 Bad Request",
                "application/json; charset=utf-8",
                json.as_bytes(),
            );
            return;
        }

        let my_gen = state.generation.load(Ordering::SeqCst);
        let lang = parse_lang(req.lang.as_deref().unwrap_or("auto"));

        let mut model_guard = state.model.lock().unwrap();
        if state.generation.load(Ordering::SeqCst) != my_gen {
            let json = serde_json::json!({"ok": false, "cancelled": true}).to_string();
            write_response(
                &mut stream,
                "200 OK",
                "application/json; charset=utf-8",
                json.as_bytes(),
            );
            return;
        }

        let infer = state.infer.lock().unwrap().clone().unwrap();
        let sampling = infer.to_sampling_params();
        let postprocess = PostprocessParams::default();

        let model = match model_guard.as_mut() {
            Some(m) => m,
            None => {
                let json = serde_json::json!({"ok": false, "error": "model missing"}).to_string();
                write_response(
                    &mut stream,
                    "500 Internal Server Error",
                    "application/json; charset=utf-8",
                    json.as_bytes(),
                );
                return;
            }
        };

        let t0 = Instant::now();
        let mut out_spec: Option<WavSpec> = None;
        let mut samples: Vec<f32> = Vec::new();
        let state_ref = Arc::clone(&state);

        let res = if model.has_streaming_vits() {
            model.synthesize_token_chunks_sync(
                &text,
                sampling,
                lang,
                postprocess,
                TokenStreamOptions {
                    block_tokens: state.block_tokens,
                    vits_left_context_tokens: None,
                },
                || state_ref.generation.load(Ordering::SeqCst) != my_gen,
                |spec, chunk| {
                    if !chunk.is_empty() {
                        if out_spec.is_none() {
                            out_spec = Some(spec);
                        }
                        samples.extend(chunk);
                    }
                    state_ref.generation.load(Ordering::SeqCst) == my_gen
                },
            )
        } else {
            match model.synthesize_sync(&text, sampling, lang, postprocess) {
                Ok((spec, pcm)) => {
                    out_spec = Some(spec);
                    samples = pcm;
                    Ok(())
                }
                Err(e) => Err(e),
            }
        };

        if state.generation.load(Ordering::SeqCst) != my_gen {
            let json = serde_json::json!({"ok": false, "cancelled": true}).to_string();
            write_response(
                &mut stream,
                "200 OK",
                "application/json; charset=utf-8",
                json.as_bytes(),
            );
            return;
        }

        match res {
            Ok(()) => {
                if let Some(spec) = out_spec {
                    let wav = encode_wav_pcm16(spec, &samples);
                    let dur = samples.len() as f64 / spec.sample_rate as f64;
                    let el = t0.elapsed().as_secs_f64();
                    eprintln!(
                        "[gsv-rs] synth {:.2}s -> {:.2}s audio (RTF {:.2}) | {}",
                        el,
                        dur,
                        if dur > 0.0 { el / dur } else { 0.0 },
                        text.chars().take(36).collect::<String>()
                    );
                    write_response(&mut stream, "200 OK", "audio/wav", &wav);
                } else {
                    let json = serde_json::json!({"ok": false, "error": "no audio generated"})
                        .to_string();
                    write_response(
                        &mut stream,
                        "500 Internal Server Error",
                        "application/json; charset=utf-8",
                        json.as_bytes(),
                    );
                }
            }
            Err(e) => {
                let json = serde_json::json!({"ok": false, "error": format!("{e}")}).to_string();
                write_response(
                    &mut stream,
                    "500 Internal Server Error",
                    "application/json; charset=utf-8",
                    json.as_bytes(),
                );
            }
        }
        return;
    }

    let json = serde_json::json!({"ok": false, "error": "not found"}).to_string();
    write_response(
        &mut stream,
        "404 Not Found",
        "application/json; charset=utf-8",
        json.as_bytes(),
    );
}

fn main() {
    env_logger::init();
    let args = Args::parse();

    let state = Arc::new(AppState {
        model: Mutex::new(None),
        infer: Mutex::new(None),
        ready: AtomicBool::new(false),
        error: Mutex::new(None),
        generation: AtomicU64::new(0),
        block_tokens: args.block_tokens,
    });

    let load_state = Arc::clone(&state);
    let model_path = args.model_path.clone();
    let ref_audio = args.ref_audio.clone();
    let ref_text = args.ref_text.clone();
    let ref_lang = parse_lang(&args.ref_lang);

    thread::spawn(move || {
        let t0 = Instant::now();
        let res = (|| -> Result<(TTSModel, InferParams), GSVError> {
            let infer = InferParams::from_bundle(&model_path)?;
            let mut model = TTSModel::from_bundle_lazy_reference(&model_path)?;
            model.process_reference_sync(&ref_audio, &ref_text, ref_lang)?;
            Ok((model, infer))
        })();
        match res {
            Ok((model, infer)) => {
                *load_state.model.lock().unwrap() = Some(model);
                *load_state.infer.lock().unwrap() = Some(infer);
                load_state.ready.store(true, Ordering::SeqCst);
                eprintln!("[gsv-rs] Ready in {:.2}s", t0.elapsed().as_secs_f64());
            }
            Err(e) => {
                *load_state.error.lock().unwrap() = Some(format!("{e}"));
                eprintln!("[gsv-rs] Load error: {e}");
            }
        }
    });

    let addr = format!("{}:{}", args.host, args.port);
    let listener = TcpListener::bind(&addr).expect("Failed to bind TCP listener");
    eprintln!("[gsv-rs] Listening on http://{addr}");

    for stream in listener.incoming() {
        if let Ok(s) = stream {
            let st = Arc::clone(&state);
            thread::spawn(move || handle_client(s, st));
        }
    }
}
