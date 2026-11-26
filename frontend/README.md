# BlackTrim browser client

```powershell
npm install
npm run dev
```

The development client runs at `http://localhost:5173` and calls the FastAPI service at
`http://localhost:8000`. It sends a multipart request with the audio file and JSON metadata, then
uses the durable job's SSE stream to update progress and render the returned scene markers.

For production, set VITE_API_BASE_URL as a public Config variable to the exact Render origin
(https://your-backend.onrender.com), without paths, trailing slashes, whitespace, or Markdown.
Set Render's CORS_ORIGINS to the exact Vercel frontend origin without a trailing slash.
After changing VITE_API_BASE_URL, redeploy on Vercel with Use existing Build Cache unchecked.
Verify /health returns 200, /openapi.json lists the parse route, and a browser upload sends POST to
the backend's /api/v1/jobs/voiceover/parse and returns 202 before following job progress.

The Editor view uploads only timeline media when an export starts. It uses the server-side
/api/v1/editor/assets and /api/v1/editor/export routes, polls durable job status, and downloads the
rendered MP4 when complete.
