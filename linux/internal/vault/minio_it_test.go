package vault

import (
	"os"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/config"
	"github.com/guillebot/cryptomako/linux/internal/s3"
)

// TestMinIOConditionalAndCopy runs against the real MinIO that
// scripts/minio-integration.sh starts (skipped otherwise): If-Match /
// If-None-Match uploads, conflict copies and a server-side rename copy.
func TestMinIOConditionalAndCopy(t *testing.T) {
	ep := os.Getenv("CRYPTOMAKO_IT_ENDPOINT")
	if ep == "" {
		t.Skip("set by scripts/minio-integration.sh")
	}
	cfg := config.Config{Endpoint: ep, Region: "us-east-1", Bucket: os.Getenv("CRYPTOMAKO_IT_BUCKET"),
		Prefix: "cond-" + time.Now().Format("150405.000000") + "/", AccessKey: os.Getenv("CRYPTOMAKO_IT_AK"),
		SecretKey: os.Getenv("CRYPTOMAKO_IT_SK"), PathStyle: true, Passphrase: "minio-conditional-test"}
	c, err := s3.New(s3.Settings{Endpoint: cfg.Endpoint, Region: cfg.Region, Bucket: cfg.Bucket, AccessKey: cfg.AccessKey, SecretKey: cfg.SecretKey})
	if err != nil {
		t.Fatal(err)
	}
	store := newS3StoreFrom(c, cfg.Prefix)
	s, err := CreateVault(store, cfg, cfg.Passphrase, cfg.Passphrase, cfg.Bucket)
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	checkConflicts(t, s)
	if store.noConditional.Load() {
		t.Fatal("MinIO should accept conditional uploads (no HEAD fallback)")
	}
	if err := s.PutFile("/move-me.txt", []byte("payload")); err != nil {
		t.Fatal(err)
	}
	if err := s.Rename("/move-me.txt", "/moved.txt"); err != nil {
		t.Fatal(err)
	}
	if got := readAll(t, s, "/moved.txt"); got != "payload" {
		t.Fatalf("%q", got)
	}
}
