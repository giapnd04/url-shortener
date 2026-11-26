# System design: URL Shortener

Tài liệu này mô tả hệ thống đang có, và nó sẽ thay đổi thế nào nếu traffic tăng 10 lần hoặc 100 lần. Số nào lấy từ benchmark thì ghi rõ nguồn là benchmarks/REPORT.md. Số nào tính ra từ số đo mà chưa đo thật thì ghi là ước lượng.

## 1. Thành phần hiện tại

```mermaid
flowchart LR
    C[Client] --> API[API ASP.NET Core 9<br/>1 instance, 2 CPU khi đo]
    API -->|cache-aside, timeout 250 ms| R[(Redis 7.4<br/>256 MB, allkeys-lru)]
    API -->|nguồn sự thật| S[(SQL Server 2022)]
    API -->|Channel có giới hạn| Q[ClickQueue trong process]
    Q --> W[ClickWriterService<br/>ghi theo lô 500 dòng / 1 giây]
    W --> S
```

- API không giữ trạng thái giữa các request. Thứ duy nhất nằm trong bộ nhớ là hàng đợi click (và cache Memory nếu bật provider đó).
- SQL Server là nguồn sự thật. Redis có thể mất bất kỳ lúc nào (ADR-003, ADR-005).
- Đọc chiếm gần hết traffic; ghi thì gồm tạo link, sửa link và ghi click.

## 2. Các luồng chính

Redirect (hit và miss), xem sơ đồ chi tiết ở README, mục "Luồng request":
1. Route constraint lọc code sai định dạng (trả 404 mà không chạm DB).
2. Tra Redis link:v2:{code}. Hit thì trả 302 luôn.
3. Miss hoặc Redis lỗi thì đọc SQL (index seek trên UX_short_links_code), rồi ghi lại vào Redis với TTL tối đa 1 giờ.
4. Đẩy click vào hàng đợi, không chờ.

Tạo link:
```mermaid
sequenceDiagram
    participant C as Client (X-Api-Key)
    participant A as API
    participant S as SQL Server
    C->>A: POST /api/links {url}
    A->>S: tìm client theo SHA-256 của key (unique index)
    loop tối đa 5 lần
        A->>S: INSERT short_links (code Base62 ngẫu nhiên)
        S-->>A: OK, hoặc lỗi trùng 2601/2627 thì sinh code khác
    end
    A-->>C: 201 Created, hoặc 503 nếu trùng cả 5 lần
```

Sửa hoặc disable link:
```mermaid
sequenceDiagram
    participant C as Client
    participant A as API
    participant S as SQL Server
    participant R as Redis
    C->>A: PATCH /api/links/{code}
    A->>S: UPDATE ... COMMIT
    A->>R: DEL link:v2:{code} (lỗi thì chỉ log, TTL là giới hạn trên)
    A-->>C: 200
```

## 3. Năng lực hiện tại (đã đo)

Theo benchmarks/REPORT.md: một instance API giới hạn 2 CPU, SQL Server 2 CPU, k6 với 20 VU chạy cùng máy, dataset 100.000 link, 80% request vào 20% số link.
- Không cache (A): 1712,9 RPS, p95 30,67 ms, 1 query SQL mỗi request.
- Có Redis đã warm (B): 3017,2 RPS, p95 25,72 ms, 0,136 query SQL mỗi request, hit ratio 0,8642.
- Redis chết (D): 1311,4 RPS, p95 56,27 ms, 0% lỗi.
- Analytics đồng bộ (E): 973,6 RPS. Đây là lý do analytics chuyển sang bất đồng bộ (ADR-006). Chế độ F (bất đồng bộ) chưa đo.

Giới hạn của các số này: k6 tranh CPU với API vì chạy cùng máy, nên số tuyệt đối thấp hơn khi chạy trên máy riêng. Chỉ nên dùng để so sánh các chế độ với nhau.

## 4. Traffic tăng 10 lần và 100 lần: cái gì nghẽn trước

Phần này là suy luận từ số đo, chưa đo thật.

10 lần (khoảng 30.000 RPS nếu lấy chế độ B làm mốc, ước lượng):
- Nghẽn đầu tiên là CPU của một instance API: ở chế độ B, CPU API đã là giới hạn trên máy đo. Cách xử lý: API không giữ trạng thái nên chạy nhiều instance sau load balancer. Khi đó cache Memory không còn dùng được, phải dùng Redis chung.
- SQL: với hit ratio 0,86, khoảng 0,136 query SQL mỗi request, tức khoảng 4.000 query đọc mỗi giây (ước lượng), toàn là index seek. Thêm vào đó là các lô ghi click: 30.000 click mỗi giây chia thành lô 500 dòng thì khoảng 60 lệnh INSERT mỗi giây (ước lượng), nhưng mỗi lệnh ghi 500 dòng. Mức này một SQL Server vẫn chịu được, nhưng cần đo lại.
- Redis một node: khoảng 30.000 GET mỗi giây vẫn nằm trong khả năng của một Redis (nó thường chịu được hàng chục nghìn lệnh mỗi giây trên một nhân). Đây là kiến thức chung, project chưa đo. Cái nguy hiểm hơn là Redis trở thành điểm chết duy nhất: chế độ D cho thấy mất Redis thì p95 tăng 83%.

100 lần (khoảng 300.000 RPS, ước lượng):
- Bảng click_events tăng nhanh nhất: 300.000 dòng mỗi giây là khoảng 26 tỉ dòng mỗi ngày. Không thể giữ ở dạng một dòng cho mỗi click trong một bảng. Cách xử lý: cộng dồn trước theo (link, ngày) thành bảng daily_link_stats (US-14), partition theo ngày, và xoá dữ liệu thô sau N ngày. Hoặc đưa event vào một message broker rồi để một consumer riêng tổng hợp.
- SQL phần đọc: khoảng 40.000 query mỗi giây trên miss (ước lượng). Cách xử lý: tăng hit ratio bằng TTL dài hơn hoặc cache hai tầng (Memory ngay trong instance, rồi tới Redis), thêm read replica cho đường redirect, và negative caching cho code không tồn tại (US-06; trong benchmark có 5% traffic luôn miss).
- Redis: chuyển sang cluster hoặc có replica. Key nóng (một link viral) làm một shard bị dồn tải, nên cache Memory tại chỗ cho các key nóng nhất giúp được.
- Sinh code: 62^7 là khoảng 3,5 nghìn tỉ tổ hợp. Theo ADR-001, xác suất trùng tăng lên khi có hàng tỉ link, nhưng retry tối đa 5 lần vẫn đủ. Nếu tỉ lệ ghi rất cao thì chuyển sang code dài 8 ký tự.
- Rate limit và hàng đợi click đang tính theo từng instance. Khi có nhiều instance thì các giới hạn này phải chuyển sang chỗ dùng chung (Redis).

## 5. Tính sẵn sàng (high availability)

Các điểm chết duy nhất hiện tại:
- Một instance API. Nếu chết thì toàn bộ dịch vụ dừng. Cách xử lý: ít nhất 2 instance sau load balancer, dùng /health/ready để rút instance hỏng ra.
- Một SQL Server. Nếu chết thì link đã nằm trong cache vẫn redirect được, còn miss trả 503 (F8, docs/failure-matrix.md). Cách xử lý: Always On availability group hoặc dịch vụ managed có failover.
- Một Redis. Nếu chết thì vẫn chạy được (fail-open) nhưng chậm hơn. Cách xử lý: replica cùng Sentinel, hoặc dịch vụ managed.

/health/live chỉ báo process còn sống. /health/ready báo SQL (Unhealthy thì 503) và Redis (chỉ Degraded, vẫn 200), để orchestrator không rút instance khỏi traffic chỉ vì cache chết.

## 6. Tính nhất quán

- Redirect có thể trả target cũ tối đa bằng TTL (1 giờ), nhưng chỉ khi DEL sau commit bị lỗi (ADR-004).
- Click: at-most-once. Crash thì mất những click đang nằm trong hàng đợi (ADR-006). Thống kê trễ khoảng 1 giây.
- Tạo link: unique index là nơi quyết định cuối cùng; không có kiểu kiểm tra "SELECT trước, INSERT sau".
- Nhiều instance: mỗi instance có hàng đợi click riêng, nên crash một instance chỉ mất phần của instance đó. Cache Memory thì không đồng bộ giữa các instance, nên production phải dùng Redis.
