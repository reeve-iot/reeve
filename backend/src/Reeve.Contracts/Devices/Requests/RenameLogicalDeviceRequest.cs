using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts.Devices.Requests;

public sealed record RenameLogicalDeviceRequest([Required] [StringLength(200)] [NoControlCharacters] string FriendlyName);
