"""Adds a DOM build to a checkout of D. Lemire's simdjson_compressed_demo, at commit 960e878.

  git clone https://github.com/simdjson/simdjson_compressed_demo && git -C simdjson_compressed_demo checkout 960e878
  python3 make-dom.py simdjson_compressed_demo
  cmake -S simdjson_compressed_demo -B simdjson_compressed_demo/build -DCMAKE_BUILD_TYPE=Release
  cmake --build simdjson_compressed_demo/build --target gz_stream_demo gz_stream_demo_dom make_data

The demo parses with simdjson's On-Demand API, which reads the three fields of its query and skips the rest of each
record. SimdJson parses every record whole before the query reads it, as simdjson's DOM API does. The new target,
gz_stream_demo_dom, is the same demo with parse_many in place of iterate_many, and the same query on the parsed
records: the fields in document order, once each. The original target is left as it is.
"""
import os
import re
import sys

API = '''#pragma once
// The parser API of the demo. By default, On-Demand (iterate_many), which reads the fields that the query asks
// for and skips the rest. With DEMO_DOM, the DOM API (parse_many), which parses and validates every document
// whole before the query reads it.
#include "simdjson.h"

#ifdef DEMO_DOM
namespace demo_json = simdjson::dom;
using demo_document = simdjson::dom::element;
#define DEMO_PARSE_MANY parse_many
#else
namespace demo_json = simdjson::ondemand;
using demo_document = simdjson::ondemand::document_reference;
#define DEMO_PARSE_MANY iterate_many
#endif
'''

DOM_ACCUMULATE = '''#ifdef DEMO_DOM
// The query on a document parsed whole: the fields in document order, once each, as the On-Demand version below.
inline void accumulate(simdjson::dom::element doc, query_result &r) {
  using namespace simdjson;
  dom::object obj = doc.get_object();
  bool active = false;
  bool admin = false;
  int64_t score = 0;
  for (dom::key_value_pair field : obj) {
    std::string_view key = field.key;
    if (key == "active") {
      active = field.value.get_bool();
    } else if (key == "user") {
      dom::array tags = field.value["tags"].get_array();
      for (dom::element tag : tags) {
        if (std::string_view(tag.get_string()) == "admin") { admin = true; }
      }
    } else if (key == "score") {
      score = field.value.get_int64();
    }
  }
  r.count++;
  if (active) {
    r.active++;
    if (admin) { r.admin_score_sum += score; }
  }
}
#else
'''

TARGET = '''
# The same demo with the DOM API: every document parsed whole (see src/demo_api.h).
add_executable(gz_stream_demo_dom src/gz_stream_demo.cpp)
target_compile_definitions(gz_stream_demo_dom PRIVATE DEMO_DOM)
target_link_libraries(gz_stream_demo_dom PRIVATE simdjson ZLIB::ZLIB frame_codecs Threads::Threads)
'''


def main(root):
    src = os.path.join(root, 'src')
    with open(os.path.join(src, 'demo_api.h'), 'w') as f:
        f.write(API)

    for name in ['ndjson_stream.h', 'parallel_ndjson.h', 'parallel_frames.h', 'gz_stream_demo.cpp']:
        path = os.path.join(src, name)
        s = open(path).read()
        for old, new in [('simdjson::ondemand::document_reference', 'demo_document'),
                         ('ondemand::document_reference', 'demo_document'),
                         ('simdjson::ondemand::parser', 'demo_json::parser'),
                         ('ondemand::parser', 'demo_json::parser'),
                         ('ondemand::document_stream', 'demo_json::document_stream'),
                         ('.iterate_many(', '.DEMO_PARSE_MANY(')]:
            s = s.replace(old, new)
        s = re.sub(r'(#include "simdjson.h"\n)', r'\1#include "demo_api.h"\n', s, count=1)
        open(path, 'w').write(s)

    path = os.path.join(src, 'records.h')
    s = open(path).read()
    start = s.index('inline void accumulate(simdjson::ondemand::document_reference')
    end = s.index('\n}\n', start) + 3
    s = s[:start] + DOM_ACCUMULATE + s[start:end] + '#endif\n' + s[end:]
    s = re.sub(r'(#include "simdjson.h"\n)', r'\1#include "demo_api.h"\n', s, count=1)
    open(path, 'w').write(s)

    path = os.path.join(root, 'CMakeLists.txt')
    s = open(path).read()
    anchor = 'target_link_libraries(gz_stream_demo PRIVATE simdjson ZLIB::ZLIB frame_codecs Threads::Threads)\n'
    s = s.replace(anchor, anchor + TARGET, 1)
    open(path, 'w').write(s)


if __name__ == '__main__':
    if len(sys.argv) != 2:
        sys.exit('usage: make-dom.py <checkout of simdjson_compressed_demo>')
    main(sys.argv[1])
