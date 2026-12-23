package main

import "testing"

// A second delivery brings a message's first words. An edit is always later than those, so its words stand, after a
// restart too.
func TestASecondDeliveryKeepsTheEditedWords(t *testing.T) {
	a := authorAdapter(t)
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
	a.applyEncrypted(deliver("100", "2", "x", 2000, editOf("m", "corrected")))
	a.applyEncrypted(deliver("100", "2", "m", 1000, wordsOf("first")))
	expectHeld(t, a, 100, "m", 2, "corrected")
}
