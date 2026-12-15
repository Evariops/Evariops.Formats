//! The two exact JSONBench tasks for the Rust side, read straight from the dataset's `file_*.json.gz` files.
//!
//!   jsonbench-files validate <dir> <files> [--no-parse]
//!       Decompresses the first <files> files, one thread per file (up to the number of logical processors), splits
//!       them into lines and validates each line as JSONBench's DataFusion loader does before it writes Parquet:
//!       strict UTF-8, a JSON object, parsed by serde_json. Prints the number of lines and of valid documents.
//!       --no-parse only decompresses and splits.
//!   jsonbench-files files-query <dir>
//!       Reads one SQL query from stdin and runs it with DataFusion on the `*.json.gz` files of <dir>, through its
//!       NDJSON reader and the five fields that JSONBench's queries read. Prints the result.

use std::env;
use std::fs::{self, File};
use std::io::{self, BufRead, BufReader, Read, Write};
use std::path::{Path, PathBuf};

use datafusion::arrow::datatypes::{DataType, Field, Fields, Schema};
use datafusion::arrow::util::pretty::pretty_format_batches;
use datafusion::datasource::file_format::file_compression_type::FileCompressionType;
use datafusion::error::{DataFusionError, Result};
use datafusion::prelude::{JsonReadOptions, SessionContext};
use flate2::read::MultiGzDecoder;
use rayon::prelude::*;

fn error(message: String) -> DataFusionError {
    DataFusionError::Execution(message)
}

/// A line JSONBench's DataFusion loader keeps: a JSON object, in valid UTF-8, that serde_json parses.
fn is_valid_json_object(line: &[u8]) -> bool {
    let trimmed = line.trim_ascii();
    trimmed.starts_with(b"{")
        && std::str::from_utf8(trimmed)
            .is_ok_and(|text| serde_json::from_str::<serde::de::IgnoredAny>(text).is_ok())
}

/// The lines and valid documents of one file.
fn validate_file(path: &Path, parse: bool) -> Result<(usize, usize)> {
    let mut reader = BufReader::with_capacity(1 << 20, MultiGzDecoder::new(File::open(path)?));
    let mut line = Vec::with_capacity(64 * 1024);
    let (mut lines, mut valid) = (0, 0);
    loop {
        line.clear();
        if reader.read_until(b'\n', &mut line)? == 0 {
            break;
        }
        if line.iter().all(u8::is_ascii_whitespace) {
            continue;
        }
        lines += 1;
        if parse && is_valid_json_object(&line) {
            valid += 1;
        }
    }
    Ok((lines, valid))
}

fn validate(dir: &str, count: usize, parse: bool) -> Result<()> {
    let mut files: Vec<PathBuf> = fs::read_dir(dir)?
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .filter(|p| {
            p.file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.starts_with("file_") && n.ends_with(".json.gz"))
        })
        .collect();
    files.sort();
    if files.len() < count {
        return Err(error(format!("only {} files in {dir}", files.len())));
    }
    files.truncate(count);
    let processors = std::thread::available_parallelism().map_or(4, |n| n.get());
    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(files.len().min(processors).max(1))
        .build()
        .map_err(|e| DataFusionError::External(Box::new(e)))?;
    let results: Vec<Result<(usize, usize)>> =
        pool.install(|| files.par_iter().map(|p| validate_file(p, parse)).collect());
    let (mut lines, mut valid) = (0, 0);
    for result in results {
        let (l, v) = result?;
        lines += l;
        valid += v;
    }
    println!("lines {lines}");
    println!("valid {valid}");
    Ok(())
}

async fn files_query(dir: &str) -> Result<()> {
    let mut query = String::new();
    io::stdin().read_to_string(&mut query)?;
    let query = query.trim().trim_end_matches(';').trim();

    let commit = Fields::from(vec![
        Field::new("operation", DataType::Utf8, true),
        Field::new("collection", DataType::Utf8, true),
    ]);
    let schema = Schema::new(vec![
        Field::new("kind", DataType::Utf8, true),
        Field::new("did", DataType::Utf8, true),
        Field::new("time_us", DataType::Int64, true),
        Field::new("commit", DataType::Struct(commit), true),
    ]);
    let ctx = SessionContext::new();
    ctx.register_json(
        "bluesky",
        dir,
        JsonReadOptions::default()
            .schema(&schema)
            .file_extension(".json.gz")
            .file_compression_type(FileCompressionType::GZIP),
    )
    .await?;
    let batches = ctx.sql(query).await?.collect().await?;
    let mut stdout = io::stdout().lock();
    writeln!(stdout, "{}", pretty_format_batches(&batches)?)?;
    Ok(())
}

#[tokio::main]
async fn main() -> Result<()> {
    let args: Vec<String> = env::args().collect();
    let arg = |i: usize| args.get(i).map(String::as_str);
    match (arg(1), arg(2), arg(3)) {
        (Some("validate"), Some(dir), Some(count)) => {
            let count = count.parse().map_err(|_| error(format!("not a number of files: {count}")))?;
            validate(dir, count, arg(4) != Some("--no-parse"))
        }
        (Some("files-query"), Some(dir), None) => files_query(dir).await,
        _ => {
            eprintln!("usage: jsonbench-files validate <dir> <files> [--no-parse] | files-query <dir>");
            std::process::exit(2);
        }
    }
}
