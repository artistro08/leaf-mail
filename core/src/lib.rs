//! Core library of the Mail app: local message store, Gmail sync, rendering and the C ABI.

mod account;
pub mod compose;
pub mod creds;
pub mod ffi;
#[cfg(feature = "test-fixtures")]
pub mod fixtures;
pub mod imap;
pub mod mime;
pub mod model;
mod oauth;
pub mod pdf;
mod people;
mod photos;
mod print;
pub mod render;
pub mod search;
pub mod service;
mod signatures;
pub mod smart;
pub mod smtp;
pub mod store;
pub mod sync;
