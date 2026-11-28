namespace Reeve.Mobile.Core.Services;

public sealed class WriteRefusedException() : ApiException(503, "The change was not saved.", "write_refused");
public sealed class WriteUnconfirmedException() : ApiException(202, "The change was committed, but not every server has confirmed it yet.", "write_unconfirmed");
