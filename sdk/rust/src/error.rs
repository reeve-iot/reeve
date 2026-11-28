//! Error type for host-capability calls.
//!
//! Every gated capability returns `Result<_, HostError>`. The Reeve host speaks
//! a small, closed set of machine-readable `error` values inside the response
//! envelope (see [`crate::host`]); this enum maps them 1:1 so callers can match
//! on intent (especially [`HostError::PermissionDenied`]) rather than parsing
//! strings.

use core::fmt;

/// A failure crossing the guest -> host capability boundary.
///
/// Variants mirror the envelope `"error"` machine values exactly. Anything the
/// SDK cannot classify (a malformed envelope, a null response offset, a JSON
/// decode failure on our side) surfaces as [`HostError::Sdk`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum HostError {
    /// `"permission_denied"` — the manifest permission gating this capability
    /// was not granted. `code` carries the gated permission code reported by the
    /// host (e.g. `"http.outbound"`), when present.
    PermissionDenied {
        /// The permission code that was denied, if the host reported one.
        code: Option<String>,
        /// The human-readable message from the envelope, if any.
        message: Option<String>,
    },

    /// `"invalid_request"` — the request the guest sent was rejected as malformed
    /// or semantically invalid by the host.
    InvalidRequest {
        /// The human-readable message from the envelope, if any.
        message: Option<String>,
    },

    /// `"host_error"` — the host attempted the operation but it failed
    /// internally (network error, downstream service failure, etc.).
    HostError {
        /// The human-readable message from the envelope, if any.
        message: Option<String>,
    },

    /// `"not_supported"` — the host does not implement this capability in the
    /// running deployment.
    NotSupported {
        /// The human-readable message from the envelope, if any.
        message: Option<String>,
    },

    /// An `error` value the SDK does not recognise (forward-compat: a newer host
    /// added an envelope error). The raw machine value is preserved.
    Unknown {
        /// The raw `"error"` machine value.
        error: String,
        /// The human-readable message from the envelope, if any.
        message: Option<String>,
    },

    /// A failure on the SDK side of the boundary: the host returned a null/empty
    /// response, the envelope did not parse, or a payload could not be
    /// (de)serialized. Never originates from the host envelope.
    Sdk(String),
}

impl HostError {
    /// `true` for [`HostError::PermissionDenied`]. Convenience for the common
    /// "degrade gracefully when ungranted" branch.
    pub fn is_permission_denied(&self) -> bool {
        matches!(self, HostError::PermissionDenied { .. })
    }

    /// The denied permission code, if this is a [`HostError::PermissionDenied`]
    /// that carried one.
    pub fn permission_code(&self) -> Option<&str> {
        match self {
            HostError::PermissionDenied { code, .. } => code.as_deref(),
            _ => None,
        }
    }

    /// The human-readable message carried by the envelope, if any.
    pub fn message(&self) -> Option<&str> {
        match self {
            HostError::PermissionDenied { message, .. }
            | HostError::InvalidRequest { message }
            | HostError::HostError { message }
            | HostError::NotSupported { message }
            | HostError::Unknown { message, .. } => message.as_deref(),
            HostError::Sdk(_) => None,
        }
    }
}

impl fmt::Display for HostError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            HostError::PermissionDenied { code, message } => {
                write!(f, "permission_denied")?;
                if let Some(c) = code {
                    write!(f, " [{c}]")?;
                }
                if let Some(m) = message {
                    write!(f, ": {m}")?;
                }
                Ok(())
            }
            HostError::InvalidRequest { message } => {
                write_kind(f, "invalid_request", message.as_deref())
            }
            HostError::HostError { message } => {
                write_kind(f, "host_error", message.as_deref())
            }
            HostError::NotSupported { message } => {
                write_kind(f, "not_supported", message.as_deref())
            }
            HostError::Unknown { error, message } => {
                write_kind(f, error, message.as_deref())
            }
            HostError::Sdk(m) => write!(f, "sdk error: {m}"),
        }
    }
}

fn write_kind(f: &mut fmt::Formatter<'_>, kind: &str, message: Option<&str>) -> fmt::Result {
    match message {
        Some(m) => write!(f, "{kind}: {m}"),
        None => write!(f, "{kind}"),
    }
}

impl std::error::Error for HostError {}

/// Result alias for host-capability calls.
pub type HostResult<T> = Result<T, HostError>;
