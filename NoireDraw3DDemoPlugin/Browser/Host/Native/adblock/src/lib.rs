//! A thin C ABI over the `adblock` crate (Brave's engine). Every string in is UTF-8 and NUL-terminated; every
//! string out is freed with `nab_string_free`. A null engine or list is tolerated and answers "not blocked".

use adblock::lists::{FilterSet, ParseOptions};
use adblock::request::Request;
use adblock::resources::Resource;
use adblock::Engine;
use std::ffi::{c_char, CStr, CString};
use std::ptr;

fn text<'a>(s: *const c_char) -> &'a str {
    if s.is_null() {
        return "";
    }
    unsafe { CStr::from_ptr(s) }.to_str().unwrap_or("")
}

fn out(s: String) -> *mut c_char {
    CString::new(s.replace('\0', "")).map(|c| c.into_raw()).unwrap_or(ptr::null_mut())
}

#[no_mangle]
pub extern "C" fn nab_filterset_new() -> *mut FilterSet {
    Box::into_raw(Box::new(FilterSet::new(false)))
}

/// Adds a list in Adblock Plus / uBlock Origin syntax. Returns the list's index plus one.
#[no_mangle]
pub extern "C" fn nab_filterset_add(set: *mut FilterSet, list: *const c_char) -> u32 {
    if set.is_null() {
        return 0;
    }
    let set = unsafe { &mut *set };
    let record = set.add_filter_list(text(list).to_string(), ParseOptions::default());
    record.source_index as u32 + 1
}

/// Builds the engine and consumes the set.
#[no_mangle]
pub extern "C" fn nab_engine_new(set: *mut FilterSet) -> *mut Engine {
    if set.is_null() {
        return ptr::null_mut();
    }
    let set = unsafe { *Box::from_raw(set) };
    Box::into_raw(Box::new(Engine::new_with_filter_set(set)))
}

/// Scriptlets and other resources, as the JSON array Brave publishes (adblock-resources/dist/resources.json).
#[no_mangle]
pub extern "C" fn nab_engine_use_resources(engine: *mut Engine, json: *const c_char) -> bool {
    if engine.is_null() {
        return false;
    }
    let engine = unsafe { &mut *engine };
    match serde_json::from_str::<Vec<Resource>>(text(json)) {
        Ok(resources) => {
            engine.use_resources(resources);
            true
        }
        Err(_) => false,
    }
}

/// True to block. `request_type` is one of the standard names (script, image, xmlhttprequest, ...).
#[no_mangle]
pub extern "C" fn nab_engine_match(
    engine: *const Engine,
    url: *const c_char,
    source_url: *const c_char,
    request_type: *const c_char,
    out_important: *mut bool,
) -> bool {
    if engine.is_null() {
        return false;
    }
    let engine = unsafe { &*engine };
    let request = match Request::new(text(url), text(source_url), text(request_type), "GET") {
        Ok(r) => r,
        Err(_) => return false,
    };
    let result = engine.check_network_request(&request);
    if !out_important.is_null() {
        unsafe { *out_important = result.important };
    }
    result.should_block()
}

/// The cosmetic work for a page, as JSON: hide_selectors, procedural_actions, exceptions, injected_script, generichide.
#[no_mangle]
pub extern "C" fn nab_engine_cosmetic(engine: *const Engine, url: *const c_char) -> *mut c_char {
    if engine.is_null() {
        return ptr::null_mut();
    }
    let engine = unsafe { &*engine };
    let resources = engine.url_cosmetic_resources(text(url));
    out(serde_json::to_string(&resources).unwrap_or_default())
}

/// Generic selectors that apply given the classes and ids present on a page (JSON arrays in, JSON array out).
#[no_mangle]
pub extern "C" fn nab_engine_class_id_selectors(
    engine: *const Engine,
    classes_json: *const c_char,
    ids_json: *const c_char,
    exceptions_json: *const c_char,
) -> *mut c_char {
    if engine.is_null() {
        return ptr::null_mut();
    }
    let engine = unsafe { &*engine };
    let classes: Vec<String> = serde_json::from_str(text(classes_json)).unwrap_or_default();
    let ids: Vec<String> = serde_json::from_str(text(ids_json)).unwrap_or_default();
    let exceptions: std::collections::HashSet<String> = serde_json::from_str(text(exceptions_json)).unwrap_or_default();
    let selectors = engine.hidden_class_id_selectors(&classes, &ids, &exceptions);
    out(serde_json::to_string(&selectors).unwrap_or_default())
}

/// The engine as bytes, for a cache on disk. Freed with `nab_bytes_free`.
#[no_mangle]
pub extern "C" fn nab_engine_serialize(engine: *const Engine, out_len: *mut usize) -> *mut u8 {
    if engine.is_null() || out_len.is_null() {
        return ptr::null_mut();
    }
    let engine = unsafe { &*engine };
    let bytes = engine.serialize();
    unsafe { *out_len = bytes.len() };
    let mut boxed = bytes.into_boxed_slice();
    let ptr = boxed.as_mut_ptr();
    std::mem::forget(boxed);
    ptr
}

#[no_mangle]
pub extern "C" fn nab_engine_deserialize(bytes: *const u8, len: usize) -> *mut Engine {
    if bytes.is_null() || len == 0 {
        return ptr::null_mut();
    }
    let slice = unsafe { std::slice::from_raw_parts(bytes, len) };
    let mut engine = Engine::default();
    match engine.deserialize(slice) {
        Ok(()) => Box::into_raw(Box::new(engine)),
        Err(_) => ptr::null_mut(),
    }
}

#[no_mangle]
pub extern "C" fn nab_bytes_free(bytes: *mut u8, len: usize) {
    if !bytes.is_null() && len > 0 {
        unsafe { drop(Box::from_raw(std::slice::from_raw_parts_mut(bytes, len))) };
    }
}

#[no_mangle]
pub extern "C" fn nab_string_free(s: *mut c_char) {
    if !s.is_null() {
        unsafe { drop(CString::from_raw(s)) };
    }
}

#[no_mangle]
pub extern "C" fn nab_engine_free(engine: *mut Engine) {
    if !engine.is_null() {
        unsafe { drop(Box::from_raw(engine)) };
    }
}

#[no_mangle]
pub extern "C" fn nab_version() -> *mut c_char {
    out(format!("noire_adblock 0.1.0 / adblock {}", env!("CARGO_PKG_VERSION")))
}
