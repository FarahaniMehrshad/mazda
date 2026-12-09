# Persian test prompts for the sales dashboard

Prompts for testing Mazda on the sales data source, grouped from simple to hard.

The columns:

شماره_سفارش، تاریخ_سفارش، تاریخ_ارسال، نوع_ارسال، نام_مشتری، نوع_مشتری، کشور، شهر، ایالت،
ناحیه، کد_کالا، گروه_کالا، زیر_گروه_کالا، نام_کالا، فروش_دلاری، فروش_تعدادی، تحفیف، سود

Notes:

- The `تحفیف` column is misspelled in the data (it should be تخفیف). The prompts keep the
  data's spelling so Mazda can match the column.
- The data looks like the "Superstore" sample. Product groups are «Furniture»,
  «Office Supplies» and «Technology», so some filter values are in English.
- Auto-learn has explored these chart types so far: bar, pie, line, scatter, tree map, and
  the column-and-line combo. Prompts 1–5, 7–12 and 14–18 stay within them.
- Prompts 6 (doughnut), 13 (map) and 19–24 go beyond them. A failure there may mean
  auto-learn has not covered that area yet, rather than a bug.

## Simple: one measure, one dimension

1. فروش دلاری هر ناحیه را در یک نمودار ستونی نشان بده.
2. سهم هر گروه کالا از کل فروش دلاری را با نمودار دایره‌ای نمایش بده.
3. روند فروش دلاری را بر اساس تاریخ سفارش با نمودار خطی رسم کن.
4. سود هر زیر گروه کالا را در یک نمودار ستونی مقایسه کن.
5. تعداد فروش (فروش_تعدادی) را به تفکیک نوع ارسال نشان بده.
6. سهم هر نوع مشتری از سود را با نمودار دونات نمایش بده.

## Comparing more than one measure

7. فروش دلاری و سود را برای هر گروه کالا کنار هم در یک نمودار ستونی نشان بده.
8. یک نمودار ترکیبی بساز: فروش دلاری به‌صورت ستون و سود به‌صورت خط، بر اساس تاریخ سفارش.
9. سود هر ناحیه را به تفکیک نوع مشتری در یک نمودار ستونی انباشته نشان بده.

## Relationships (scatter)

10. نمودار پراکندگی فروش دلاری در برابر سود بساز؛ اندازهٔ نقطه‌ها بر اساس فروش_تعدادی و هر نقطه یک نام کالا باشد. آیا محصولات پرفروش لزوماً سودآورند؟
11. رابطهٔ تحفیف و سود را با نمودار پراکندگی به تفکیک زیر گروه کالا نشان بده.

## Hierarchy and geography

12. یک نمودار درختی از فروش دلاری به تفکیک گروه کالا و زیر گروه کالا بساز.
13. فروش دلاری هر ایالت را روی نقشه نمایش بده.
14. ده شهری را که بیشترین فروش دلاری را داشته‌اند در یک نمودار ستونی مرتب‌شده نشان بده.

## Filtering

15. فقط برای گروه کالای «Technology»، سود هر زیر گروه کالا را نشان بده.
16. فروش دلاری مشتریان از نوع «Corporate» را به تفکیک ناحیه نمایش بده.

## Design settings

17. یک نمودار ستونی از فروش دلاری هر ناحیه بساز، عنوانش را «فروش به تفکیک ناحیه» بگذار، برچسب مقادیر را روی ستون‌ها نشان بده و راهنما را پنهان کن.
18. نمودار دایره‌ای سهم گروه‌های کالا را با درصدها روی برش‌ها و رنگ‌بندی دلخواه بساز.

## Insight questions (the chart type is left to Mazda)

19. کدام محصولات زیان‌ده‌اند؟ آن‌ها را به ترتیب بیشترین زیان نشان بده.
20. مشتریان کلیدی ما چه کسانی هستند؟ پنج مشتری با بیشترین سود را نشان بده.
21. کدام نوع ارسال برای کدام ناحیه بیشتر استفاده شده است؟

## Probing limits

These ask for things the app may not support, such as computed columns and two-step analysis.
They show whether Mazda says so clearly instead of building the wrong chart.

22. میانگین فاصلهٔ تاریخ سفارش تا تاریخ ارسال را برای هر نوع ارسال نشان بده.
23. حاشیهٔ سود (سود تقسیم بر فروش دلاری) هر زیر گروه کالا را مقایسه کن.
24. یک داشبورد با سه کارت بساز: روند فروش در زمان، سهم گروه‌های کالا، و ده محصول پرسود.
