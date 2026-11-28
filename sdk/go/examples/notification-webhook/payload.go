package main

import "encoding/json"

func marshalNotification(title, message string) ([]byte, error) {
	return json.Marshal(struct {
		Title   string `json:"title"`
		Message string `json:"message"`
	}{Title: title, Message: message})
}
