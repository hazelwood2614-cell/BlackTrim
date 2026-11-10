# REA Studio browser client

```powershell
npm install
npm run dev
```

The development client runs at `http://localhost:5173` and calls the FastAPI service at
`http://localhost:8000`. It sends a multipart request with the audio file and JSON metadata, then
uses the durable job's SSE stream to update progress and render the returned scene markers.
