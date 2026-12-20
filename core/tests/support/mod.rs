//! Test helpers shared by the integration tests.

// Each test crate uses a different part of the helpers.
#![allow(dead_code)]

pub mod fake_http;
pub mod fake_imap;
pub mod fake_smtp;
pub mod google;
