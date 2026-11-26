# Failure matrix (requirement mục 15), chạy lại ngày 2026-11-26

Mỗi kịch bản ghi: hành vi mong đợi, cách tái hiện, bằng chứng (tên test hoặc lệnh), kết quả lần chạy này, và trạng thái. Lần chạy này: 55 unit test và 56 integration test pass (dotnet test UrlShortener.sln, Docker Desktop 29.9.3, SQL Server 2022 và Redis 7.4 chạy bằng Testcontainers).

## F1. Redis chết

- Mong đợi: redirect vẫn chạy qua SQL; log Warning; /health/ready báo Degraded (HTTP 200).
- Tái hiện: dừng container Redis giữa chừng (Testcontainers StopAsync), sau đó bật lại.
- Bằng chứng: RedisOutageTests.Redirect_survives_redis_outage_and_cache_resumes_after_restart. Ngoài ra có chế độ D của benchmark: 0% lỗi, 1 DB query mỗi request, p95 56,27 ms (benchmarks/REPORT.md).
- Kết quả: pass.
- Trạng thái: đạt, nhưng còn một lỗi mở. Sau khi Redis bật lại, kết nối của API thỉnh thoảng bị kẹt quá 30 giây (3 trên 36 lần chạy, xem docs/bugs.md). Redirect vẫn đúng trong lúc kẹt, chỉ không dùng được cache.

## F2. Redis chậm

- Mong đợi: timeout ngắn, chuyển sang SQL, không treo request.
- Tái hiện: chạy CLIENT PAUSE 1500 ALL trên Redis của test (Redis giữ lại mọi lệnh trong 1,5 giây), rồi gọi redirect một link đã được cache.
- Bằng chứng: SlowRedisTests.Slow_redis_times_out_quickly_and_redirect_is_served_from_sql (phải xong dưới 1,2 giây).
- Kết quả: lần đầu FAIL, redirect mất 1,587 giây. Nguyên nhân: StackExchange.Redis chỉ kiểm tra AsyncTimeout (250 ms) theo nhịp heartbeat, khoảng mỗi giây một lần, nên 250 ms không phải giới hạn cứng. Sửa: mỗi lệnh Redis trong RedisLinkCache được bọc bằng Task.WaitAsync(Cache:RedisOperationTimeout, mặc định 250 ms). Sau khi sửa: pass 3 trên 3 lần chạy riêng, và pass trong lần chạy cả bộ.
- Trạng thái: đã sửa trong lần drill này.

## F3. Update link trong lúc có request đọc

- Mong đợi: request đến sau khi commit đi tới target mới; TTL giới hạn dữ liệu cũ.
- Bằng chứng: CacheAsideTests.Update_after_caching_sends_the_next_redirect_to_the_new_target và CacheAsideTests.Disable_after_caching_returns_410_not_the_cached_redirect.
- Kết quả: pass.
- Trạng thái: đạt với trường hợp tuần tự. Race giữa một lần miss đang đọc và một lần update chưa được tái hiện (ADR-004, để giai đoạn 2).

## F4. Xoá cache (DEL) thất bại sau update

- Mong đợi: request vẫn thành công, log lỗi, dữ liệu tự đúng lại sau khi hết TTL.
- Bằng chứng: CacheAsideTests.Failed_invalidation_does_not_fail_the_update (cache giả ném lỗi khi Remove). RedisOutageTests cũng kiểm tra PATCH vẫn trả 200 khi Redis tắt.
- Kết quả: pass.
- Trạng thái: đạt. Phần "tự đúng sau TTL" là hệ quả của TTL, chưa có test chờ hết TTL thật.

## F5. Key nóng hết hạn khi có 200 request đồng thời (stampede)

- Trạng thái: để giai đoạn 2 (US-09), không làm trong 30 ngày.

## F6. Dò liên tục các code không tồn tại

- Trạng thái: để giai đoạn 2 (US-06, negative cache hoặc rate limit). Hiện mỗi request như vậy tốn một query SQL; benchmark có 5% traffic là code không tồn tại.

## F7. Sinh code trùng liên tục

- Mong đợi: dừng sau N lần thử, trả lỗi có kiểm soát.
- Bằng chứng: CreateLinkTests.Collision_on_every_attempt_returns_503_after_bounded_retries (đúng 5 lần thử) và CreateLinkTests.Duplicate_code_twice_then_third_attempt_succeeds.
- Kết quả: pass.
- Trạng thái: đạt.

## F8. SQL Server chết

- Mong đợi: link đã có trong cache vẫn redirect được trong thời gian TTL; miss trả 503; /health/ready báo Unhealthy.
- Tái hiện: SqlDownFactory, trong đó connection string trỏ tới cổng 1 trên loopback (không có gì lắng nghe ở đó), còn Redis là thật.
- Bằng chứng: SqlOutageTests.Cached_link_still_redirects_while_sql_is_down, SqlOutageTests.Cache_miss_returns_503_with_retry_after_not_500, SqlOutageTests.Readiness_is_unhealthy_while_sql_is_down.
- Kết quả: trước lần drill này không có test nào. Đọc code thì thấy miss sẽ rơi vào GlobalExceptionHandler và trả 500. Sửa: thêm DatabaseUnavailableHandler, nhận diện SqlException ở mức kết nối (class từ 20 trở lên, hoặc một số mã như -2, 53, 4060, 10061) và trả 503 kèm Retry-After 5 giây, log Warning. Các lỗi SQL khác vẫn là 500. Sau khi sửa: 3 test pass.
- Trạng thái: đã sửa. Rủi ro còn lại: mã lỗi của SqlClient trên Linux có thể khác Windows. Lần đầu CI chạy các test này trên ubuntu sẽ xác nhận điều đó.
- Trade-off: chỉ những link nóng đã nằm trong cache mới sống sót khi SQL chết. Link mới tạo thì không tạo được, analytics không ghi được (lô ghi lỗi sẽ bị bỏ và đếm ở failed).

## F9. Hàng đợi analytics đầy, hoặc app tắt đột ngột (P1)

- Mong đợi: xử lý theo chính sách đã chọn (bỏ và đếm), số event bị mất được đếm.
- Bằng chứng: ClickQueueTests.Full_queue_drops_and_counts_instead_of_blocking, ClickQueueTests.Stop_flushes_clicks_that_are_still_queued, ClickQueueTests.Failed_batch_is_counted_and_the_worker_keeps_going.
- Kết quả: pass.
- Trạng thái: đạt khi tắt app bình thường. Khi crash hoặc kill -9 thì những click còn trong hàng đợi mất mà không được đếm (at-most-once, ADR-006). Điều này đã được ghi nhận, không có test.
