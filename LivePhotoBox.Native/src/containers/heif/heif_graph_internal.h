#pragma once

#include "foundation/portable_internal.h"
#include "foundation/sha256_core.h"
#include "binary/binary_io.h"
#include "containers/isobmff.h"
#include "containers/heif_internal.h"
#include "protocols/samsung_inventory.h"
#include <array>
#include <algorithm>
#include <cstring>
#include <functional>
#include <limits>
#include <map>
#include <new>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace lpb::containers::heif_detail {

using lpb::binary_reader;
using lpb::containers::heif_graph_error;

    struct locator_box {
        size_t start{};
        size_t size{};
        size_t header_size{};
        size_t body_start{};
        size_t body_size{};
        char type[5]{};
    };

    enum class locator_result { present, absent, malformed };

    struct locator_item {
        uint32_t id{};
        uint32_t type{};
        std::string content_type;
        std::string name,uri_type;
    };

    struct auxiliary_property {
        uint32_t item_id{};
        std::string type;
    };

    struct heif_extent { uint64_t offset{}; uint64_t length{}; };

    struct heif_item_location {
        uint32_t id{};
        uint32_t type{};
        std::string content_type;
        std::vector<heif_extent> extents;
        heif_extent contiguous{};
    };

    struct heif_reference {
        std::string type;
        uint32_t from{};
        std::vector<uint32_t> targets;
    };

struct ipma_entry {
    uint32_t item_id{};
    std::vector<uint16_t> associations;
};

struct xmp_rewrite_extent { uint64_t offset{}, length{}, index{}; };

struct xmp_rewrite_location {
    uint32_t id{};
    uint16_t method{};
    std::vector<xmp_rewrite_extent> extents;
    size_t table_begin{}, table_end{};
};

struct xmp_rewrite_graph {
    locator_box meta{}, iinf{}, iloc{}, iref{}, idat{};
    bool has_iref{}, has_idat{};
    uint32_t primary{}, xmp{};
    std::vector<locator_box> top, children;
    std::vector<locator_item> items;
    std::vector<xmp_rewrite_location> locations;
    std::map<uint32_t, std::vector<uint32_t>> derived_dependencies;
    std::map<uint32_t, std::vector<uint32_t>> metadata_owners;
    std::vector<heif_reference> references;
    std::map<uint32_t,uint16_t> item_protection;
    bool multiple_primary_xmp{false};
};

    bool parse_children_strict(const uint8_t* data, size_t start, size_t end,
        std::vector<locator_box>& out);
    bool is_type(const locator_box& box, const char* type) noexcept;
    bool read_c_string(const uint8_t* data, size_t& p, size_t end, std::string& value);
    bool parse_heif_auxiliary_properties(const uint8_t* data, const locator_box& iprp,
        const std::vector<locator_item>& items, std::vector<auxiliary_property>& auxc_items,
        std::string& error, heif_graph_error& failure);
    bool parse_iinf(const uint8_t* data, const locator_box& iinf,
        std::vector<locator_item>& out_items, std::string* failure = nullptr,
        heif_graph_error* graph_failure = nullptr);
    bool read_uint_local(binary_reader& reader, size_t size, uint64_t& value);
    bool parse_iloc_for_item(binary_reader& reader, size_t iloc_body, size_t iloc_end,
        uint32_t target_item_id, uint64_t data_size, uint64_t idat_body, uint64_t idat_size, bool has_idat,
        uint64_t* out_offset, uint64_t* out_length, bool* out_found);
    locator_result locate_item(const uint8_t* input, size_t input_size, uint32_t wanted_type,
        const char* label, uint64_t* out_offset, uint64_t* out_length, std::string& error,
        uint32_t preferred_item_id = 0);
    std::string item_type_string(uint32_t type);
    const heif_item_location* find_location(
        const std::vector<heif_item_location>& locations, uint32_t id);
    const locator_item* find_item(const std::vector<locator_item>& items, uint32_t id);
    bool is_supported_derived_type(uint32_t type) noexcept;
    bool parse_auxiliary_graph(const uint8_t* input, size_t input_size,
        std::vector<lpb_auxiliary_item_facts>& output, std::string& error, heif_graph_error& failure);
uint32_t read_u32_at(const uint8_t* data, size_t position) noexcept;
void append_u16(std::vector<uint8_t>& output, uint16_t value);
void append_u32(std::vector<uint8_t>& output, uint32_t value);
void write_be_value(std::vector<uint8_t>& output, size_t position, size_t size, uint64_t value);
uint64_t read_be_value(const std::vector<uint8_t>& input, size_t position, size_t size) noexcept;
bool make_box(const char type[4], const std::vector<uint8_t>& payload,
    std::vector<uint8_t>& output);
bool append_child(const std::vector<uint8_t>& input, const locator_box& parent,
    const std::vector<uint8_t>& child, std::vector<uint8_t>& output);
bool rebuild_parent(const std::vector<uint8_t>& input, const locator_box& parent,
    size_t children_start, const std::map<std::string_view, const std::vector<uint8_t>*>& replacements,
    std::vector<uint8_t>& output, std::string& error);
bool parse_ipma(const std::vector<uint8_t>& input, const locator_box& ipma,
    std::vector<ipma_entry>& entries, std::string& error);
bool build_ipma(const std::vector<ipma_entry>& entries, std::vector<uint8_t>& output);
bool shift_iloc_file_extents(const std::vector<uint8_t>& input, const locator_box& iloc,
    size_t insertion_point, uint64_t delta, std::vector<uint8_t>& output, std::string& error);
bool parse_xmp_rewrite_graph(std::span<const uint8_t> input,
    xmp_rewrite_graph& graph, std::string& error);
void append_u64_xmp(std::vector<uint8_t>& output, uint64_t value);

} // namespace lpb::containers::heif_detail
