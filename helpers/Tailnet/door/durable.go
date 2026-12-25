package main

import "os"

// replaceFile writes data beside path and moves it over path only once the bytes are on the disk, so a power cut leaves
// the old file or the new one. NTFS journals the rename but not the data: renamed before the sync, the file could come
// back the right length and full of zeros.
func replaceFile(path string, data []byte) error {
	temporary := path + ".tmp"
	file, err := os.OpenFile(temporary, os.O_WRONLY|os.O_CREATE|os.O_TRUNC, 0o600)
	if err != nil {
		return err
	}
	_, err = file.Write(data)
	if err == nil {
		err = file.Sync()
	}
	if closing := file.Close(); err == nil {
		err = closing
	}
	if err != nil {
		return err
	}
	return os.Rename(temporary, path)
}
