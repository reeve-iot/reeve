pub mod alerts;
pub mod blocks;
pub mod cameras;
pub mod core;
pub mod devices;
pub mod flows;
pub mod http;
pub mod panel;
pub mod peers;

pub mod script;
pub mod services;
pub mod storage;

use crate::Call;
use crate::host::{Answer, fail};
use serde_json::{Map, Value};

pub struct Group {
    pub operations: &'static [&'static str],
    pub facts: &'static str,
    pub call: fn(&Call) -> Answer,
}

const GROUPS: &[Group] = &[
    core::GROUP,
    http::GROUP,
    cameras::GROUP,
    blocks::GROUP,
    alerts::GROUP,
    script::GROUP,
    flows::GROUP,
    panel::GROUP,
    peers::GROUP,
    devices::GROUP,
    storage::GROUP,
    services::GROUP,
];

pub fn operations() -> Vec<&'static str> {
    GROUPS
        .iter()
        .flat_map(|group| group.operations.iter().copied())
        .collect()
}

pub fn facts() -> Map<String, Value> {
    GROUPS
        .iter()
        .flat_map(|group| {
            serde_json::from_str::<Map<String, Value>>(group.facts).expect("the facts")
        })
        .collect()
}

pub fn call(call: &Call) -> Answer {
    match GROUPS
        .iter()
        .find(|group| group.operations.contains(&call.operation))
    {
        Some(group) => (group.call)(call),
        None => fail("OPERATION_UNKNOWN", call.operation),
    }
}
