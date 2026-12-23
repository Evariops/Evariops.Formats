// simdjson's DOM parser measured as bench/Evariops.Formats.SimdJson.Benchmarks measures SimdJson (walk mode):
// 400 ms warm-up, then the best of 15 rounds of 100 ms, one logical processor (SIMDJSON_BENCH_CORE, default 4).
// Parse only, and parse + recursive walk (same sum as ParseAndReadBenchmarks.WalkUtf8, so the checksums can be compared).
// usage: harness file.json [kernel...]   (kernels: icelake haswell westmere arm64 fallback; default icelake haswell, arm64 on ARM64)
#include "simdjson.h"
#include <chrono>
#include <cstdio>
#include <cstdlib>
#ifdef __APPLE__
#include <pthread.h>
#else
#include <sched.h>
#endif
#include <string>
#include <vector>

using clk = std::chrono::steady_clock;

static double walk(simdjson::dom::element e) {
  switch (e.type()) {
    case simdjson::dom::element_type::OBJECT: {
      double o = 0;
      for (auto field : simdjson::dom::object(e)) { o += double(field.key.size()) + walk(field.value); }
      return o;
    }
    case simdjson::dom::element_type::ARRAY: {
      double a = 0;
      for (auto item : simdjson::dom::array(e)) { a += walk(item); }
      return a;
    }
    case simdjson::dom::element_type::STRING: return double(std::string_view(e).size());
    case simdjson::dom::element_type::INT64: return double(int64_t(e));
    case simdjson::dom::element_type::UINT64: return double(uint64_t(e));
    case simdjson::dom::element_type::DOUBLE: return double(e);
    default: return 1;
  }
}

template <class F> static double measure(size_t bytes, F action) {
  auto start = clk::now();
  while (clk::now() - start < std::chrono::milliseconds(400)) { action(); }
  double best = 1e300;
  for (int round = 0; round < 15; round++) {
    long iterations = 0;
    start = clk::now();
    std::chrono::duration<double> elapsed{};
    do {
      action();
      iterations++;
      elapsed = clk::now() - start;
    } while (elapsed < std::chrono::milliseconds(100));
    best = std::min(best, elapsed.count() / double(iterations));
  }
  return double(bytes) / best / 1e9;
}

int main(int argc, char **argv) {
  if (argc < 2) { std::fprintf(stderr, "usage: %s file.json [kernel...]\n", argv[0]); return 2; }
#ifdef __APPLE__
  // macOS pins no thread: this class of service asks for the performance cores.
  pthread_set_qos_class_self_np(QOS_CLASS_USER_INTERACTIVE, 0);
#else
  const char *core_env = std::getenv("SIMDJSON_BENCH_CORE");
  int core = core_env ? std::atoi(core_env) : 4;
  cpu_set_t set;
  CPU_ZERO(&set);
  CPU_SET(core, &set);
  if (sched_setaffinity(0, sizeof(set), &set) != 0) { std::fprintf(stderr, "note: not pinned\n"); }
#endif

  simdjson::padded_string json;
  if (simdjson::padded_string::load(argv[1]).get(json)) { std::fprintf(stderr, "cannot read %s\n", argv[1]); return 1; }
  std::vector<std::string> kernels;
  for (int i = 2; i < argc; i++) { kernels.emplace_back(argv[i]); }
#ifdef __aarch64__
  if (kernels.empty()) { kernels = {"arm64"}; }
#else
  if (kernels.empty()) { kernels = {"icelake", "haswell"}; }
#endif

  std::string name = argv[1];
  name = name.substr(name.find_last_of('/') + 1);
  name = name.substr(0, name.rfind(".json"));
  for (const std::string &kernel : kernels) {
    auto impl = simdjson::get_available_implementations()[kernel];
    if (!impl || !impl->supported_by_runtime_system()) { std::printf("%-16s %-9s unsupported\n", name.c_str(), kernel.c_str()); continue; }
    simdjson::get_active_implementation() = impl;
    simdjson::dom::parser parser;
    if (parser.allocate(json.size())) { return 1; }
    double checksum = 0;
    double parse = measure(json.size(), [&] { simdjson::dom::element root; if (parser.parse(json).get(root)) { std::abort(); } });
    double walked = measure(json.size(), [&] { simdjson::dom::element root; if (parser.parse(json).get(root)) { std::abort(); } checksum = walk(root); });
    std::printf("%-16s %-9s parse %6.2f  parse+walk %6.2f  checksum %.17g\n", name.c_str(), kernel.c_str(), parse, walked, checksum);
  }
  return 0;
}
