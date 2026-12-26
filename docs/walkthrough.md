# Two attempts, one ERP update

[Watch the captioned walkthrough (50 seconds, MP4)](media/walkthrough.mp4?raw=1) · [Run the sample](../README.md#run-locally) · [See the publish sequence](reliability.md)

The recording uses the local Blazor app, separate PostgreSQL databases for the hub and mock ERP and synthetic data. The demo switches roles in a single browser. The final panel shows the response from the mock ERP receipts endpoint.

## 00:00 · Import a frame assembly

Alex selects **Load sample** and **Preview changes**. Revision R2 of `FRAME-01` calls for four uprights, a crossbar kit and eight fasteners.

![New import page with the BOM editor, illustrated frame assembly and Load sample action](media/import.png)

## 00:10 · Compare the proposed revision

Morgan reviews the differences against ERP version 1. The new plan doubles the upright quantity, removes the brace and adds the crossbar kit with its fasteners. The ERP owns the safety tag, so the import preserves it even though the JSON omits it.

![Component review showing the updated quantity, removed brace, two added lines and preserved safety tag](media/review.png)

## 00:19 · Approve and publish

Morgan selects **Approve and publish**. Release Hub saves the approval, audit entry and publish job together. The worker can now deliver the approved plan even if Morgan closes the browser.

## 00:24 · Follow the retry

The mock ERP commits version 2 and deliberately returns HTTP 503. **Publish history** records the failed acknowledgement. The worker retries with the same release ID. The ERP recognizes the request and returns the saved receipt.

![Publish history shows Retry scheduled followed by Published, with ERP version 2 confirmed](media/published.png)

[View the same release on a phone-sized screen](media/published-mobile.png)

## 00:35 · Verify the outcome

Riley opens **Operations**. **Needs attention** is empty after recovery. Selecting **Published** shows one release with two attempts.

![Published queue showing one FRAME-01 release at version 2 after two attempts](media/operations.png)

At **00:43**, the recording checks the ERP independently. With the local demo running, open [the receipt list](http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts) or use curl.

```bash
curl -fsS http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts
```

On a fresh run, the array contains one receipt. Its `releaseId` matches the release URL, `revision` is `R2` and `version` is `2`. A second write would have advanced the version again.

To explore a different failure, try the [operator recovery drill](local-demo.md#recover-a-delivery) or the [worker crash test](reliability.md#recover-from-a-real-worker-crash).
