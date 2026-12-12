# Persian test prompts for the sales dashboard

Prompts for testing Mazda on the sales data source, grouped from simple to hard.

The columns:

شماره_سفارش، تاریخ_سفارش، تاریخ_ارسال، نوع_ارسال، نام_مشتری، نوع_مشتری، کشور، شهر، ایالت،
ناحیه، کد_کالا، گروه_کالا، زیر_گروه_کالا، نام_کالا، فروش_دلاری، فروش_تعدادی، تحفیف، سود

Notes:

- The `تحفیف` column is misspelled in the data (it should be تخفیف). The prompts keep the
  data's spelling so Mazda can match the column.
- Every prompt needs only what tart's catalogue can do: add a chart card and put columns in
  its data roles. Prompts that need anything else (filter values, sorting or top N, value
  labels, the legend, slice percentages, counts, computed columns) were removed.
- The data roles of each chart type come from the recordings (see `AssignChartField`). No
  recording has shown the stacked column chart's roles yet, so prompt 9 cannot be planned
  until one does.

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
