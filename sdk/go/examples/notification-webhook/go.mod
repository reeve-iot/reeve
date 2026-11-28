module github.com/reeve-iot/reeve/sdk/go/examples/notification-webhook

go 1.24

require github.com/reeve-iot/reeve/sdk/go v0.0.0

// Build the example against the SDK source in this repo. Remove this replace to
// build against the module at a commit (go get github.com/reeve-iot/reeve/sdk/go@<commit>).
replace github.com/reeve-iot/reeve/sdk/go => ../..

require github.com/extism/go-pdk v1.1.3 // indirect
