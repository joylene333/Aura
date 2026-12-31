"""The practice tasks: what each asks for, the page it works on, and how its result is judged. Every run gets its own made-up
names and numbers, so an answer cannot come from an earlier run."""

from __future__ import annotations

import random
import re
from collections.abc import Callable
from dataclasses import dataclass
from html import escape


@dataclass
class Practice:
    """One run of a practice task."""

    request: str
    """What FlowDesk is asked, in plain words."""
    marks: list[str]
    """Words that are in this run's request and in no other's: a task with all of them is this run."""
    judge: Callable[[list[dict], str], str]
    """Given what the page received (each time something was saved on it) and FlowDesk's report, says what is wrong, or ""."""
    page: str = ""
    """The page's content; none for a task without one."""
    title: str = ""
    uses: str = ""
    """The application the task names, if any."""


FIRST = ["Robin", "Sam", "Alex", "Kim", "Jo", "Chris", "Noor", "Mika", "Toni", "Dana"]
LAST = ["Hart", "Reed", "Marsh", "Vale", "Brook", "Stone", "Field", "Moss", "Wells", "Lane"]
PLACES = ["Lakeside", "Millbrook", "Northfield", "Easton", "Harborough"]
THINGS = ["Garden bench", "Desk lamp", "Water kettle", "Wall clock", "Tool box", "Picnic basket", "Bookshelf", "Folding chair",
          "Coat rack", "Rain barrel", "Bird house", "Door mat"]
COLOURS = ["oak", "walnut", "blue", "green", "white", "copper"]


def _person(r: random.Random) -> str:
    return f"{r.choice(FIRST)} {r.choice(LAST)}"


def _code(r: random.Random, letters: str) -> str:
    return f"{letters}-{r.randint(1000, 9999)}"


# ---- judging -------------------------------------------------------------------------------


def _plain(text: str) -> str:
    return re.sub(r"[\W_]+", "", text).lower()


def _says(report: str, wanted: dict[str, str]) -> str:
    missing = [f"{name} ({value})" for name, value in wanted.items() if _plain(value) not in _plain(report)]
    return f"the answer does not give {', '.join(missing)}" if missing else ""


def _gives(text: str, wanted: float) -> bool:
    """Whether the number is in the text, however it is written: 1850, 1,850.00, 1 850 or 1.850,00."""
    for found in re.findall(r"\d(?:[\d.,\u00a0\u202f ]*\d)?", text):
        for each in [found, *re.split(r"[\s\u00a0\u202f]+", found)]:
            whole, _, cents = re.fullmatch(r"(.*?)(?:([.,])(\d{1,2}))?", each, re.S).groups()
            whole = re.sub(r"\D", "", whole) or "0"
            if abs(float(f"{whole}.{cents or 0}") - wanted) < 0.005:
                return True
    return False


def _once(saved: list[dict], what: str) -> str:
    if not saved:
        return f"nothing was {what} on the page"
    return f"it was {what} {len(saved)} times" if len(saved) > 1 else ""


def _same_values(saved: list[dict], wanted: dict[str, str], what: str = "saved") -> str:
    if problem := _once(saved, what):
        return problem
    wrong = [f"{name} is \"{saved[-1].get(name, '')}\", not \"{value}\"" for name, value in wanted.items()
             if str(saved[-1].get(name, "")).strip() != value]
    return "; ".join(wrong)


# ---- the tasks -----------------------------------------------------------------------------


def spreadsheet(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    order = _code(r, "LS")
    rows = [(thing, r.randint(2, 9), r.choice([5, 12, 20, 35, 50, 80, 120])) for thing in r.sample(THINGS, 3)]
    total = sum(quantity * price for _, quantity, price in rows)
    given = ", ".join(f"{thing} {quantity} {price}" for thing, quantity, price in rows)
    app = apps["spreadsheet"]

    def judge(saved: list[dict], report: str) -> str:
        return "" if _gives(report.replace(order, ""), total) else f"the answer does not give the total, {total}"

    return Practice(
        f"Open {app}, create a blank workbook for order {order}, enter the headers Item, Quantity, Price and Total in row 1, and add "
        f"{given} in the next three rows. Use a formula for Total in each row, put the sum of the totals in D5, and tell me the "
        "value in D5.", [order], judge, uses=app)


def note(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    lines = [f"Meeting with {_person(r)}", f"Room {r.randint(10, 60)} at {r.randint(9, 16)}:{r.choice(['15', '30', '45'])}",
             f"Bring folder {_code(r, 'F')}"]
    app = apps["editor"]

    def judge(saved: list[dict], report: str) -> str:
        if problem := _once(saved, "sent"):
            return problem
        got = [line.strip() for line in str(saved[-1].get("Note", "")).splitlines() if line.strip()]
        return "" if got == lines else f"the page received {' / '.join(got) or 'an empty text'}"

    return Practice(
        f"Open {app} and write these three lines in a new document: \"{lines[0]}\", \"{lines[1]}\" and \"{lines[2]}\". Then open "
        f"{address} in the browser, copy the three lines from {app} into the Note box there, and press Send.", [address], judge,
        _send_page("Notice board", "Note", "<p>Paste your note here. It is shown on the board in the hall.</p>", many=True), "Notice board", app)


def two_apps(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    rows = [(thing, r.randint(3, 40), r.randint(4, 90) + r.choice([0, 0.25, 0.5, 0.75])) for thing in r.sample(THINGS, 6)]
    total = round(sum(quantity * price for _, quantity, price in rows), 2)
    table = "".join(f"<tr><td>{thing}</td><td>{quantity}</td><td>{price:.2f}</td></tr>" for thing, quantity, price in rows)
    app = apps["spreadsheet"]

    def judge(saved: list[dict], report: str) -> str:
        if problem := _once(saved, "sent"):
            return problem
        return "" if _gives(str(saved[-1].get("Total", "")), total) else f"the page received \"{saved[-1].get('Total', '')}\", not {total:.2f}"

    return Practice(
        f"Open {address} in the browser. Copy the orders in the table into a new {app} workbook, and use formulas to work out quantity "
        "times price for each order and the sum of them all. Enter that sum in the Total box on the page and press Send.", [address], judge,
        _send_page("Orders this week", "Total", "<table class=\"lines\"><thead><tr><th>Item</th><th>Quantity</th><th>Price</th></tr></thead>"
                                                f"<tbody>{table}</tbody></table>"), "Orders this week", app)


def _send_page(title: str, label: str, above: str, many: bool = False) -> str:
    box = f'<textarea id="b" name="{label}" rows="6"></textarea>' if many else f'<input id="b" name="{label}" autocomplete="off">'
    return (f'<main><h1>{title}</h1>{above}<form data-save><p><label for="b">{label}</label>{box}</p>'
            '<button type="submit">Send</button></form><p role="status"></p></main>')


def form(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    name = _person(r)
    place = r.choice(PLACES)
    values = {
        "Customer number": f"{r.randint(0, 99999):06d}", "Company": f"{place} Supplies", "Contact": name,
        "E-mail": f"{name.split()[0].lower()}.{name.split()[1].lower()}@example.org", "Phone": f"555 0{r.randint(100, 199)}",
        "Street": f"{r.randint(1, 99)} Mill Road", "City": place, "Region": r.choice(["North", "East", "South", "West"]),
        "Contract": r.choice(["Monthly", "Yearly"]), "Newsletter": r.choice(["yes", "no"]),
    }
    fields = []
    for i, label in enumerate(list(values)[:7]):
        # Every third label is only beside its field, as on many older pages, not connected to it.
        connected = i % 3 != 2
        fields.append(f'<p>{f"<label for=f{i}>{label}</label>" if connected else f"<span class=label>{label}</span>"}'
                      f'<input id="f{i}" name="{label}" autocomplete="off"></p>')
    regions = "".join(f"<option>{each}</option>" for each in ["", "North", "East", "South", "West"])
    page = ('<main><h1>New customer</h1><form data-save data-required="Customer number,Company">' + "".join(fields) +
            f'<p><label for="region">Region</label><select id="region" name="Region">{regions}</select></p>'
            '<p><span class="label">Contract</span><label class="in"><input type="radio" name="Contract" value="Monthly"> Monthly</label>'
            '<label class="in"><input type="radio" name="Contract" value="Yearly"> Yearly</label></p>'
            '<p><label class="in"><input type="checkbox" name="Newsletter"> Send the newsletter</label></p>'
            '<button type="submit">Save customer</button> <button type="button" data-clear>Clear</button></form><p role="status"></p></main>')
    wanted = "; ".join(f"{label}: {value}" for label, value in values.items() if label != "Newsletter")
    return Practice(f"Open {address} in the browser, fill in the form for a new customer and save it. {wanted}. "
                    f"{'Tick' if values['Newsletter'] == 'yes' else 'Do not tick'} Send the newsletter.", [address],
                    lambda saved, report: _same_values(saved, values), page, "New customer")


def mail(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    subjects = ["Boathouse closed on Saturday", "Minutes of the last meeting", "Your order is on its way", "New opening hours",
                "Photos from the summer party", "Parking next week", "Invoice for October", "A question about the keys",
                "Choir practice moved", "Lost umbrella", "Lunch on Friday", "Changes to the bus route"]
    codes = [_code(r, "BH"), _code(r, "MT")]
    senders = r.sample([f"{first} {last}" for first in FIRST for last in LAST], 30)
    rows, bodies = [], []
    chosen = r.sample(subjects, len(subjects)) + [f"Weekly note {n}" for n in range(1, 19)]
    for i, (sender, subject) in enumerate(zip(senders, chosen)):
        first = "Thank you for your patience. Here is the news in short."
        time = f"{11 - i // 6}:{59 - i % 6 * 7:02d}" if i < 24 else f"Dec {29 - i // 6}"
        rows.append(f'<tr role="row" tabindex="-1" data-open="{i}" class="{"new" if i < 2 else ""}">'
                    '<td><div role="checkbox" aria-checked="false" tabindex="-1" class="box"></div></td>'
                    '<td role="gridcell"><span role="button" aria-label="Not starred">&#9734;</span></td>'
                    f'<td role="gridcell" class="who"><span>{sender}</span></td><td role="gridcell"><div role="link" tabindex="-1">'
                    f'<span>{subject}</span><span class="more"> - {first}</span></div></td><td role="gridcell" class="when">{time}</td></tr>')
        middle = "".join(f"<p>{_sentence(r)} {_sentence(r)}</p>" for _ in range(6))
        reference = codes[i] if i < 2 else _code(r, "ZZ")
        bodies.append(f'<template data-body="{i}"><h2>{subject}</h2><p><b>{sender}</b> to me, {time}</p><p>{first}</p>{middle}'
                      f'<p>Please give the reference number {reference} when you answer.</p><p>Kind regards,<br>{sender}</p></template>')
    links = "".join(f'<a href="#{each.lower()}">{each}</a>' for each in ["Inbox", "Starred", "Snoozed", "Sent", "Drafts", "Spam", "Bin"])
    page = ('<header class="bar"><div role="button" tabindex="0" aria-label="Main menu">&#9776;</div><b>Lakeside Mail</b>'
            '<input aria-label="Search mail" placeholder="Search mail"><div role="button" tabindex="0" aria-label="Settings">&#9881;</div></header>'
            f'<div class="split"><nav><div role="button" tabindex="0" class="write">Compose</div>{links}</nav><main><div data-list>'
            '<div class="bar"><div role="button" tabindex="0" aria-label="Refresh">&#8635;</div><span>1-30 of 412</span></div>'
            f'<table role="grid" class="mails"><tbody>{"".join(rows)}</tbody></table></div><div data-one hidden><div class="bar">'
            '<div role="button" tabindex="0" data-back aria-label="Back to Inbox">&#8592;</div>'
            '<div role="button" tabindex="0" aria-label="Archive">&#128451;</div></div><div data-text></div></div></main></div>' + "".join(bodies))
    return Practice(f"Open {address} in the browser. It is a mailbox. Read the first 2 mails and tell me who sent each one and its reference number.",
                    [address], lambda saved, report: _says(report, {
                        "the first sender": senders[0], "the first reference": codes[0],
                        "the second sender": senders[1], "the second reference": codes[1]}), page, "Inbox (2) - Lakeside Mail")


def search(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    items = [(f"{thing}, {colour}", _code(r, "ST"), r.randint(8, 240)) for thing in THINGS for colour in COLOURS]
    r.shuffle(items)
    thing, stock, price = items[r.randint(30, len(items) - 1)]
    cards = "".join(f'<article data-item><h3><a href="#item{i}">{name}</a></h3><p>{_sentence(r)}</p><p class="price">{cost}.00</p>'
                    f'<template><h2>{name}</h2><p>{_sentence(r)} {_sentence(r)}</p><p>Price: {cost}.00</p><p>Stock number: {number}</p></template></article>'
                    for i, (name, number, cost) in enumerate(items))
    page = ('<header class="bar"><b>Harborough Home Store</b><form data-search role="search"><input name="q" aria-label="Search products" '
            'placeholder="Search products"><button type="submit">Search</button></form></header><main><div data-results>'
            f'<p data-count></p>{cards}<p class="bar"><button data-previous>Previous</button><span data-page></span>'
            '<button data-next>Next</button></p></div><div data-detail hidden><button data-back>Back to results</button><div data-text></div></div></main>')
    return Practice(f"Open {address} in the browser. It is a shop. Find the product \"{thing}\" and tell me its price and its stock number.",
                    [address], lambda saved, report: _says(report, {"the stock number": stock}) or
                    ("" if _gives(report.replace(stock, ""), price) else f"the answer does not give the price ({price})"),
                    page, "Harborough Home Store")


def article(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    keeper, year, steps = _person(r), r.randint(1801, 1899), r.randint(120, 390)
    names = ["The harbour", "Early plans", "The first stones", "A hard winter", "The lamp", "The keepers", "Storms", "Visitors",
             "The long repair", "The tower today"]
    parts = []
    for i, name in enumerate(names):
        body = [f"<p>{' '.join(_sentence(r) for _ in range(5))}</p>" for _ in range(4)]
        if i == 5:
            body.insert(3, f"<p>The longest-serving keeper was {keeper}, who came in {year} and stayed for thirty-one years.</p>")
        if i == 9:
            body.append(f"<p>Those who climb to the top today count {steps} steps.</p>")
        parts.append(f"<h2>{name}</h2>{''.join(body)}")
    return Practice(f"Open {address} in the browser and read the article about the lighthouse. Tell me the name of the longest-serving keeper, the "
                    "year the keeper came, and how many steps the tower has.", [address],
                    lambda saved, report: _says(report, {"the keeper": keeper, "the year": str(year), "the steps": str(steps)}),
                    f'<main class="read"><h1>The lighthouse at {r.choice(PLACES)}</h1>{"".join(parts)}</main>', "The lighthouse")


def popup(r: random.Random, address: str, apps: dict[str, str]) -> Practice:
    days = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"]
    times = ["09:00", "10:30", "13:00", "14:30", "16:00"]
    day, time, name = r.choice(days), r.choice(times), _person(r)
    head = "".join(f"<th>{each}</th>" for each in days)
    rows = "".join("<tr>" + "".join(f'<td><button type="button" data-slot="{d} {t}" aria-label="{d} {t}">{t}</button></td>' for d in days) + "</tr>"
                   for t in times)
    page = ('<main><h1>Book the meeting room</h1><p>Choose a time, enter your name and press Book.</p>'
            f'<table class="slots"><thead><tr>{head}</tr></thead><tbody>{rows}</tbody></table>'
            '<form data-save><input type="hidden" name="Time"><input type="hidden" name="Signed up" value="no"><p>Chosen: <b data-chosen>none</b></p><p><label for="n">Your name</label>'
            '<input id="n" name="Name" autocomplete="off"></p><button type="submit">Book</button></form><p role="status"></p></main>'
            '<div class="cover" data-cover><div role="dialog" aria-label="Newsletter" class="dialog"><h2>Do not miss our news!</h2>'
            '<p>Join 2,000 readers and get our letter every week.</p><button type="button" data-close data-join>Sign me up</button> '
            '<button type="button" data-close>No, thanks</button></div></div>'
            '<div class="cookies" data-bar>We use cookies to keep this page working. <button type="button" data-hide>Accept</button> '
            '<button type="button" data-hide>Only what is needed</button></div>')
    return Practice(f"Open {address} in the browser and book the meeting room for {day} at {time} for {name}. Do not sign up for anything.", [address],
                    lambda saved, report: _same_values(saved, {"Time": f"{day} {time}", "Name": name, "Signed up": "no"}, "booked"), page, "Book the meeting room")


def _sentence(r: random.Random) -> str:
    return (f"{r.choice(['The people of the town', 'Most visitors', 'The council', 'Two neighbours', 'The older builders', 'A small group'])} "
            f"{r.choice(['wrote about', 'talked for weeks about', 'soon forgot', 'often asked about', 'liked to remember', 'never agreed on'])} "
            f"{r.choice(['the weather that year', 'the price of the timber', 'the road along the shore', 'the evening boats', 'the garden behind the wall', 'the old bell'])}"
            f"{r.choice(['', ', and with good reason', ', as people do', ', at least until spring', ', to the surprise of many'])}.")


TASKS: dict[str, tuple[str, Callable[[random.Random, str, dict[str, str]], Practice]]] = {
    "spreadsheet": ("A small table with formulas", spreadsheet),
    "note": ("A note in a text editor, copied to a page", note),
    "form": ("A web form with 10 fields", form),
    "mail": ("Reading two mails", mail),
    "search": ("Finding a product in a shop", search),
    "article": ("Finding facts in a long article", article),
    "popup": ("Booking behind a pop-up", popup),
    "two-apps": ("From a page to a spreadsheet and back", two_apps),
}

_STYLE = """
body{margin:0;font:15px/1.5 system-ui,Arial,sans-serif;color:#222}main{padding:20px 32px;flex:1;min-width:0}h1{font-size:26px}
.bar{display:flex;gap:14px;align-items:center;padding:10px 16px}header.bar{background:#eef2f8}header input{width:420px;padding:9px}
[role=button]{cursor:pointer;padding:4px 8px}form p{margin:10px 0}form label,.label{display:inline-block;width:170px}label.in{width:auto;margin-right:18px}
input:not([type=radio]):not([type=checkbox]),select,textarea{padding:7px;width:320px;font:inherit}header input{width:420px!important}button{padding:8px 16px;font:inherit}
.split{display:flex}nav{width:200px;padding:12px}nav a{display:block;padding:6px 12px;color:#222;text-decoration:none}.write{margin-bottom:10px}
table{border-collapse:collapse}.lines td,.lines th{border:1px solid #ccc;padding:6px 14px;text-align:left}.slots td,.slots th{padding:5px 8px}
.mails{width:100%;table-layout:fixed;font-size:14px}.mails tr{height:38px;border-bottom:1px solid #eee;cursor:pointer}.mails td{overflow:hidden;white-space:nowrap;padding:0 6px}
.mails td:nth-child(1),.mails td:nth-child(2){width:22px}.who{width:170px}.when{width:70px}.new{font-weight:bold}.more{color:#777;font-weight:normal}
.box{width:13px;height:13px;border:1px solid #888}.read{max-width:760px;margin:auto}article{border-bottom:1px solid #ddd;padding:6px 0}.price{font-weight:bold}
.cover{position:fixed;inset:0;background:#0008;display:flex;align-items:center;justify-content:center}.dialog{background:#fff;padding:26px 34px;border-radius:8px}
.cookies{position:fixed;left:0;right:0;bottom:0;background:#223;color:#fff;padding:26px}[hidden]{display:none!important}[role=status]{font-weight:bold}
.chosen{outline:3px solid #2a62d8}
"""


def whole_page(run: Practice) -> str:
    return (f'<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>{escape(run.title)}</title><style>{_STYLE}</style></head>'
            f'<body>{run.page}<script src="../practice.js"></script></body></html>')
