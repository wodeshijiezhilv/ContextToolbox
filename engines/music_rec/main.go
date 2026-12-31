package main

import (
	"bytes"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"

	ncm "github.com/XiaoMengXinX/NeteaseCloudMusic-Audio-Recognize-Reverse"
	"github.com/alexgorbatchev/goshazam"
	szaudio "github.com/alexgorbatchev/goshazam/pkg/audio"
	szclient "github.com/alexgorbatchev/goshazam/pkg/client"
	"github.com/alexgorbatchev/goshazam/pkg/models"
)

const engineVersion = "0.1.0"

type TrackResult struct {
	ID         string  `json:"id"`
	Title      string  `json:"title"`
	Artist     string  `json:"artist"`
	Album      string  `json:"album"`
	CoverURL   string  `json:"cover_url"`
	DurationMS int64   `json:"duration_ms"`
	OffsetMS   int64   `json:"offset_ms"`
	Score      float64 `json:"score"`
	URL        string  `json:"url"`
}

type EngineResult struct {
	Status     string       `json:"status"` // matched | no_match | skipped | timeout | error
	DurationMS int64        `json:"duration_ms"`
	Error      string       `json:"error"`
	Track      *TrackResult `json:"track,omitempty"`
}

type OutputPayload struct {
	OK        bool                    `json:"ok"`
	ElapsedMS int64                   `json:"elapsed_ms"`
	AudioSec  float64                 `json:"audio_sec"`
	Engines   map[string]EngineResult `json:"engines"`
	Error     string                  `json:"error,omitempty"`
}

type VersionPayload struct {
	Name    string   `json:"name"`
	Version string   `json:"version"`
	Engines []string `json:"engines"`
}

func main() {
	if len(os.Args) < 2 {
		printUsage()
		os.Exit(1)
	}

	switch strings.ToLower(os.Args[1]) {
	case "version", "--version", "-v":
		out, _ := json.Marshal(VersionPayload{
			Name:    "MusicRecEngine",
			Version: engineVersion,
			Engines: []string{"netease", "shazam"},
		})
		fmt.Println(string(out))
		return
	case "recognize":
		runRecognize(os.Args[2:])
	case "help", "--help", "-h":
		printUsage()
	default:
		fmt.Fprintf(os.Stderr, "unknown subcommand: %s\n", os.Args[1])
		printUsage()
		os.Exit(1)
	}
}

func printUsage() {
	fmt.Fprintln(os.Stderr, "usage:")
	fmt.Fprintln(os.Stderr, "  MusicRecEngine version")
	fmt.Fprintln(os.Stderr, "  MusicRecEngine recognize --input <wav_path> [--engines both|netease|shazam] [--ncm-duration 0] [--shazam-proxy direct|url] [--shazam-fallback-proxy direct|url] [--ncm-proxy direct|url] [--timeout 10] [--lang zh-CN] [--shazam-lang en-US] [--shazam-country US]")
}

func runRecognize(args []string) {
	fs := flag.NewFlagSet("recognize", flag.ContinueOnError)
	fs.SetOutput(os.Stderr)

	inputPath := fs.String("input", "", "path to 16kHz mono 16-bit PCM WAV file")
	enginesFlag := fs.String("engines", "both", "engines to query: both | netease | shazam")
	ncmDuration := fs.Float64("ncm-duration", 0, "NetEase clip duration in seconds (0 = adaptive 2..16s)")
	shazamProxy := fs.String("shazam-proxy", "direct", "primary proxy URL for Shazam or 'direct'")
	shazamFallbackProxy := fs.String("shazam-fallback-proxy", "", "fallback proxy URL for Shazam if primary errors/times out")
	ncmProxy := fs.String("ncm-proxy", "direct", "proxy URL for NetEase or 'direct'")
	timeoutSec := fs.Int("timeout", 10, "per-engine timeout in seconds")
	_ = fs.String("lang", "zh-CN", "legacy language flag (kept for compatibility)")
	shazamLang := fs.String("shazam-lang", "en-US", "preferred metadata language for Shazam")
	shazamCountry := fs.String("shazam-country", "US", "catalog country endpoint for Shazam (e.g. US, CN, GB)")

	if err := fs.Parse(args); err != nil {
		writeErrorJSON(err.Error())
		os.Exit(1)
	}
	if strings.TrimSpace(*inputPath) == "" {
		writeErrorJSON("--input is required")
		os.Exit(1)
	}
	if *timeoutSec <= 0 {
		*timeoutSec = 10
	}
	if *timeoutSec > 60 {
		*timeoutSec = 60
	}

	rawBytes, err := os.ReadFile(*inputPath)
	if err != nil {
		writeErrorJSON("failed to read input file: " + err.Error())
		os.Exit(1)
	}
	if len(rawBytes) < 44 {
		writeErrorJSON("input audio file is too small")
		os.Exit(1)
	}

	runNcm, runShazam, err := parseEngines(*enginesFlag)
	if err != nil {
		writeErrorJSON(err.Error())
		os.Exit(1)
	}

	timeout := time.Duration(*timeoutSec) * time.Second
	start := time.Now()

	payload := OutputPayload{
		OK:      true,
		Engines: make(map[string]EngineResult, 2),
	}

	var audioSec float64
	if decoded, decErr := ncm.DecodeLimit(rawBytes, 17); decErr == nil && decoded.SampleRate > 0 {
		audioSec = float64(len(decoded.PCM)) / float64(decoded.SampleRate)
	} else if seg, wavErr := szaudio.DecodeWAVBytes(rawBytes); wavErr == nil {
		audioSec = seg.DurationSeconds()
	}
	payload.AudioSec = audioSec

	var mu sync.Mutex
	var wg sync.WaitGroup

	if runNcm {
		wg.Add(1)
		go func() {
			defer wg.Done()
			res := queryNetEase(rawBytes, *ncmDuration, *ncmProxy, timeout)
			mu.Lock()
			payload.Engines["netease"] = res
			mu.Unlock()
		}()
	} else {
		payload.Engines["netease"] = EngineResult{Status: "skipped"}
	}

	if runShazam {
		wg.Add(1)
		go func() {
			defer wg.Done()
			res := queryShazamWithFallback(rawBytes, *shazamProxy, *shazamFallbackProxy, *shazamLang, *shazamCountry, timeout)
			mu.Lock()
			payload.Engines["shazam"] = res
			mu.Unlock()
		}()
	} else {
		payload.Engines["shazam"] = EngineResult{Status: "skipped"}
	}

	wg.Wait()
	payload.ElapsedMS = time.Since(start).Milliseconds()

	enabledCount := 0
	failedCount := 0
	for _, r := range payload.Engines {
		if r.Status == "skipped" {
			continue
		}
		enabledCount++
		if r.Status == "error" || r.Status == "timeout" {
			failedCount++
		}
	}

	if enabledCount > 0 && failedCount == enabledCount {
		payload.OK = false
	}

	out, _ := json.Marshal(payload)
	fmt.Println(string(out))

	if !payload.OK {
		os.Exit(2)
	}
}

func parseEngines(s string) (bool, bool, error) {
	switch strings.ToLower(strings.TrimSpace(s)) {
	case "", "both", "all":
		return true, true, nil
	case "netease", "ncm":
		return true, false, nil
	case "shazam", "sz":
		return false, true, nil
	default:
		return false, false, fmt.Errorf("invalid --engines value: %q (expected both|netease|shazam)", s)
	}
}

func buildHTTPClient(proxySpec string, timeout time.Duration) (*http.Client, error) {
	tr := &http.Transport{
		TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12},
	}
	ps := strings.TrimSpace(proxySpec)
	if ps == "" || strings.EqualFold(ps, "direct") {
		tr.Proxy = nil // explicitly bypass environment proxies
	} else {
		u, err := url.Parse(ps)
		if err != nil {
			return nil, fmt.Errorf("invalid proxy URL %q: %w", ps, err)
		}
		if u.Scheme == "" || u.Host == "" {
			return nil, fmt.Errorf("proxy URL missing scheme or host: %q", ps)
		}
		tr.Proxy = http.ProxyURL(u)
	}
	return &http.Client{
		Transport: tr,
		Timeout:   timeout,
	}, nil
}

func queryNetEase(rawBytes []byte, reqDuration float64, proxySpec string, timeout time.Duration) EngineResult {
	t0 := time.Now()
	hc, err := buildHTTPClient(proxySpec, timeout)
	if err != nil {
		return EngineResult{Status: "error", DurationMS: time.Since(t0).Milliseconds(), Error: err.Error()}
	}

	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()

	client := &ncm.Client{
		HTTP:     hc,
		Duration: reqDuration,
		Offset:   0,
	}
	resp, err := client.Recognize(ctx, rawBytes)
	elapsed := time.Since(t0).Milliseconds()
	if err != nil {
		status := "error"
		if errors.Is(err, context.DeadlineExceeded) || errors.Is(ctx.Err(), context.DeadlineExceeded) || strings.Contains(strings.ToLower(err.Error()), "timeout") {
			status = "timeout"
		}
		return EngineResult{Status: status, DurationMS: elapsed, Error: err.Error()}
	}

	if resp.Code != 200 {
		return EngineResult{
			Status:     "error",
			DurationMS: elapsed,
			Error:      fmt.Sprintf("NetEase API returned code %d", resp.Code),
		}
	}

	track, err := parseNetEaseTrack(resp.Data)
	if err != nil {
		return EngineResult{Status: "error", DurationMS: elapsed, Error: err.Error()}
	}
	if track == nil {
		return EngineResult{Status: "no_match", DurationMS: elapsed}
	}
	return EngineResult{
		Status:     "matched",
		DurationMS: elapsed,
		Track:      track,
	}
}

func parseNetEaseTrack(data json.RawMessage) (*TrackResult, error) {
	trimmed := bytes.TrimSpace(data)
	if len(trimmed) == 0 || bytes.Equal(trimmed, []byte("null")) {
		return nil, nil
	}

	var envelope struct {
		Result []struct {
			StartTime float64 `json:"startTime"`
			Score     float64 `json:"score"`
			Song      struct {
				ID       int64  `json:"id"`
				Name     string `json:"name"`
				Duration int64  `json:"duration"`
				DT       int64  `json:"dt"`
				Artists  []struct {
					Name string `json:"name"`
				} `json:"artists"`
				AR []struct {
					Name string `json:"name"`
				} `json:"ar"`
				Album struct {
					Name   string `json:"name"`
					PicURL string `json:"picUrl"`
				} `json:"album"`
				AL struct {
					Name   string `json:"name"`
					PicURL string `json:"picUrl"`
				} `json:"al"`
			} `json:"song"`
		} `json:"result"`
	}

	if err := json.Unmarshal(trimmed, &envelope); err != nil {
		return nil, fmt.Errorf("failed to parse NetEase response data: %w", err)
	}
	if len(envelope.Result) == 0 {
		return nil, nil
	}

	top := envelope.Result[0]
	if strings.TrimSpace(top.Song.Name) == "" {
		return nil, nil
	}

	var artists []string
	if len(top.Song.Artists) > 0 {
		for _, a := range top.Song.Artists {
			if strings.TrimSpace(a.Name) != "" {
				artists = append(artists, strings.TrimSpace(a.Name))
			}
		}
	} else {
		for _, a := range top.Song.AR {
			if strings.TrimSpace(a.Name) != "" {
				artists = append(artists, strings.TrimSpace(a.Name))
			}
		}
	}

	albumName := strings.TrimSpace(top.Song.Album.Name)
	coverURL := strings.TrimSpace(top.Song.Album.PicURL)
	if albumName == "" {
		albumName = strings.TrimSpace(top.Song.AL.Name)
	}
	if coverURL == "" {
		coverURL = strings.TrimSpace(top.Song.AL.PicURL)
	}
	if strings.HasPrefix(coverURL, "http://") {
		coverURL = "https://" + strings.TrimPrefix(coverURL, "http://")
	}

	dur := top.Song.Duration
	if dur <= 0 {
		dur = top.Song.DT
	}

	idStr := ""
	songURL := ""
	if top.Song.ID > 0 {
		idStr = strconv.FormatInt(top.Song.ID, 10)
		songURL = "https://music.163.com/#/song?id=" + idStr
	}

	offsetMS := int64(top.StartTime)
	if offsetMS < 0 {
		offsetMS = 0
	}

	return &TrackResult{
		ID:         idStr,
		Title:      strings.TrimSpace(top.Song.Name),
		Artist:     strings.Join(artists, " / "),
		Album:      albumName,
		CoverURL:   coverURL,
		DurationMS: dur,
		OffsetMS:   offsetMS,
		Score:      top.Score,
		URL:        songURL,
	}, nil
}

const shazamIPhoneUA = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148"

func normalizeProxyKey(p string) string {
	s := strings.TrimSpace(p)
	if s == "" || strings.EqualFold(s, "direct") {
		return "direct"
	}
	return s
}

func sanitizeShazamError(err error) string {
	if err == nil {
		return ""
	}
	msg := err.Error()
	low := strings.ToLower(msg)
	if strings.Contains(low, "status 429") || strings.Contains(low, "too many requests") {
		return "HTTP 429: 当前出口 IP 请求过于频繁，Shazam 临时限流（可切换代理节点或稍后重试）"
	}
	if strings.Contains(low, "status 403") {
		return "HTTP 403: Shazam 拒绝当前出口 IP 或请求（可切换代理节点）"
	}
	// 去除冗长 HTML 错误页
	if idx := strings.Index(low, "<!doctype"); idx >= 0 {
		msg = strings.TrimSpace(msg[:idx])
	} else if idx := strings.Index(low, "<html"); idx >= 0 {
		msg = strings.TrimSpace(msg[:idx])
	}
	if len(msg) > 220 {
		msg = msg[:220] + "..."
	}
	return msg
}

func queryShazamWithFallback(rawBytes []byte, primaryProxy, fallbackProxy, lang, country string, timeout time.Duration) EngineResult {
	primary := normalizeProxyKey(primaryProxy)
	fallback := strings.TrimSpace(fallbackProxy)

	res := queryShazam(rawBytes, primary, lang, country, timeout)
	if (res.Status == "error" || res.Status == "timeout") && fallback != "" {
		fbNorm := normalizeProxyKey(fallback)
		if !strings.EqualFold(fbNorm, primary) {
			fmt.Fprintf(os.Stderr, "shazam primary (%s) failed (%s), retrying via fallback (%s)\n", primary, res.Error, fbNorm)
			fbTimeout := timeout
			if fbTimeout > 8*time.Second {
				fbTimeout = 8 * time.Second
			}
			res2 := queryShazam(rawBytes, fbNorm, lang, country, fbTimeout)
			res2.DurationMS += res.DurationMS
			if res2.Status == "matched" || res2.Status == "no_match" {
				return res2
			}
			res2.Error = fmt.Sprintf("主线路(%s): %s | 备用(%s): %s", primary, res.Error, fbNorm, res2.Error)
			return res2
		}
	}
	return res
}

func queryShazam(rawBytes []byte, proxySpec, lang, country string, timeout time.Duration) EngineResult {
	t0 := time.Now()
	hc, err := buildHTTPClient(proxySpec, timeout)
	if err != nil {
		return EngineResult{Status: "error", DurationMS: time.Since(t0).Milliseconds(), Error: err.Error()}
	}

	seg, err := szaudio.DecodeWAVBytes(rawBytes)
	if err != nil {
		return EngineResult{Status: "error", DurationMS: time.Since(t0).Milliseconds(), Error: "WAV decode failed: " + err.Error()}
	}

	if strings.TrimSpace(lang) == "" {
		lang = "en-US"
	}
	if strings.TrimSpace(country) == "" {
		country = "US"
	}

	// 单次请求不做库内快速重试，避免 429 限流时反复撞墙拉长冷却时间
	retryCfg := szclient.RetryConfig{
		MaxAttempts:     1,
		InitialInterval: 300 * time.Millisecond,
		MaxInterval:     500 * time.Millisecond,
		RetryStatuses:   map[int]bool{},
	}

	szHTTP := szclient.NewHTTPClient(
		szclient.WithHTTPClient(hc),
		szclient.WithLanguage(lang),
		szclient.WithUserAgent(shazamIPhoneUA),
		szclient.WithRetryConfig(retryCfg),
	)

	sz := goshazam.New(
		goshazam.WithHTTPClient(szHTTP),
		goshazam.WithLanguage(lang),
		goshazam.WithEndpointCountry(country),
		goshazam.WithUserAgent(shazamIPhoneUA),
		goshazam.WithTimeZone("Asia/Shanghai"),
	)

	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()

	resp, err := sz.RecognizeAudio(ctx, seg)
	elapsed := time.Since(t0).Milliseconds()
	if err != nil {
		status := "error"
		if errors.Is(err, context.DeadlineExceeded) || errors.Is(ctx.Err(), context.DeadlineExceeded) || strings.Contains(strings.ToLower(err.Error()), "timeout") {
			status = "timeout"
		}
		return EngineResult{Status: status, DurationMS: elapsed, Error: sanitizeShazamError(err)}
	}

	if resp == nil || resp.Track == nil || strings.TrimSpace(resp.Track.Title) == "" {
		return EngineResult{Status: "no_match", DurationMS: elapsed}
	}

	return EngineResult{
		Status:     "matched",
		DurationMS: elapsed,
		Track:      extractShazamTrack(resp),
	}
}

func extractShazamTrack(resp *models.ResponseTrack) *TrackResult {
	t := resp.Track
	album := ""
	for _, sec := range t.Sections {
		if !strings.EqualFold(sec.Type, "SONG") {
			continue
		}
		for _, md := range sec.Metadata {
			titleLow := strings.ToLower(strings.TrimSpace(md.Title))
			if titleLow == "album" || strings.Contains(md.Title, "专辑") || strings.Contains(md.Title, "專輯") {
				album = strings.TrimSpace(md.Text)
				break
			}
		}
		if album != "" {
			break
		}
	}

	var offsetMS int64
	if len(resp.Matches) > 0 && resp.Matches[0].Offset > 0 {
		offsetMS = int64(resp.Matches[0].Offset * 1000)
	}

	cover := strings.TrimSpace(t.PhotoURL)
	if strings.HasPrefix(cover, "http://") {
		cover = "https://" + strings.TrimPrefix(cover, "http://")
	}

	urlStr := strings.TrimSpace(t.ShazamURL)
	if urlStr == "" && t.Key != "" {
		urlStr = "https://www.shazam.com/track/" + t.Key
	}

	return &TrackResult{
		ID:         strings.TrimSpace(t.Key),
		Title:      strings.TrimSpace(t.Title),
		Artist:     strings.TrimSpace(t.Subtitle),
		Album:      album,
		CoverURL:   cover,
		DurationMS: 0,
		OffsetMS:   offsetMS,
		Score:      0,
		URL:        urlStr,
	}
}

func writeErrorJSON(msg string) {
	out, _ := json.Marshal(OutputPayload{
		OK:      false,
		Engines: map[string]EngineResult{},
		Error:   msg,
	})
	fmt.Println(string(out))
}
