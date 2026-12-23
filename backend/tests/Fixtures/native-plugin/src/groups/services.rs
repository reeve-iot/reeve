use super::Group;
use crate::Call;
use crate::host::{Answer, fail};

pub const GROUP: Group = Group {
    operations: &[],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    fail("OPERATION_UNKNOWN", call.operation)
}
