# Changelog

All notable changes to this project are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.5.1] - 2027-01-01

### Fixed

- `list_connections`, asked about a database, always says what is known of the rights of the login. It
  spoke only when the login was an administrator: its silence could mean that nothing was found, or that
  the check had failed.
- `server_info`, on a server limited to one connection, says when the rights could not be checked, and
  the next call checks again. It answered that nothing showed an administrator, and kept that
  answer until the server was restarted.

## [0.5.0] - 2027-01-01

Each call names the database it works on, and the server can be limited to one database. Several
conversations can share one server without moving the target of one another.

### Added

- `--config <path>` gives the file of connections, to the server and to `configure` alike. It comes
  before `FACETS_CONFIG_PATH`, which still works.
- `serve --connection <label>` limits the server to one connection, given by its label or its number,
  for a gateway that runs one server per database. `list_connections` is not offered, the descriptions
  name that target only, and `server_info` says nothing of the machine. The server refuses to start
  when the connection is unknown, shares its label, or names no database. Without the option, every
  connection is offered, and the conversation goes from one to another.
- The files that a limited server gives as links have a folder of their own for each target, and its own
  space. A server limited to one database never gives the file of another, even on the same port.

### Changed

- Each call names the database it works on: the tools that read or write one take `connection`, a label or
  a number, and `database` for a connection that names a server only. Nothing is remembered from one call
  to the next, since conversations may share the server: one used to move the target of another, and an
  annotation could go to the wrong dictionary. Both can be left out when a single connection is declared
  and names its database.
- `use_connection` becomes `list_connections`, since it no longer selects. It lists the connections and,
  for one of them, the databases its login can open, or whether the login is an administrator. Its
  parameter `id` becomes `connection`. A client that keeps permissions by tool name asks again.
- The folder of an export is given with it, in the parameter `folder` of `query_to_file`, and each answer
  repeats it. `use_export_folder` becomes `list_export_folders`, which only lists those already there.
- `server_info` no longer names a selected connection.
- A connection added, or a password replaced, while the server runs counts from the next call.
- An argument the executable does not know is refused, and the reason written to the error output. It
  was ignored before: a misspelled option started the server on the default file.
- `Create-FacetsLogin.sql` asks for two values instead of four, the database and the password. The login
  is named after the database, `facets_mcp_<database>`, so the script can run for several databases of an
  instance: it failed on the second one, the login existing already. A login created before keeps its name
  and its rights.
- `configure add` asks again for a label that another connection has, or that is made of digits only.

### Fixed

- The `configure` commands given by `server_info`, and by a call that finds no connection, name the file
  the server reads when it is not the default one. Typed as they were given, they wrote to the default
  file, and the server never saw the connection.
- Exports of the same label sent together to the same folder each get their file. They chose the same
  name, and all but one failed.

### Upgrading from 0.4.1

Stop every instance, then replace the executable. The dictionary stays as it is, and so do the
connections and the logins already created.

Two tools have a new name: `use_connection` is now `list_connections`, and `use_export_folder` is now
`list_export_folders`. A client that keeps permissions by tool name asks for them again. Instructions you
wrote for your agent that name the old tools need to change. With a connection that names a server only,
the agent now gives the database in each call.

## [0.4.1] - 2026-12-22

Several instances started with the same configuration, as some MCP clients do, no longer stop one
another when they give their files as links.

### Fixed

- A port already taken kept the server from starting, and the agent lost every tool, `query` included.
  The server now starts. The instance that holds the port gives the files of the others, and another
  takes over within ten seconds when it stops. This takes the same `FACETS_LISTEN_URL` and
  `FACETS_PUBLIC_URL` in each. When something else holds the port, `query_to_file` is refused without
  running the query, and the other tools answer.
- An export could fail when the files of an old one were deleted at the same moment.

### Changed

- `server_info` says whether exports are files or links, whether the links are answered, and whether this
  instance or another one answers for them.
- Links can be used on a workstation, without a gateway, with the same address in both variables.
  `server_info` then gives the paths and the `configure` commands, which it keeps to itself behind a
  gateway.

### Upgrading from 0.4.0

Stop every instance, then replace the executable: an instance of 0.4.0 that still holds the port makes the
new ones refuse exports. The dictionary stays as it is.

## [0.4.0] - 2026-12-22

Behind an MCP gateway, `query_to_file` gives a link to download the file, and the export goes on when
the call ends. Without the two variables that turn this on, files go to the workstation as in 0.3.0.

### Added

- Files given as links, turned on by `FACETS_LISTEN_URL` and `FACETS_PUBLIC_URL` together.
  `query_to_file` waits five seconds, then returns the link: a longer export goes on without the call,
  and its link says where it stands. The server listens on its own machine only and authenticates
  nobody: that is for the gateway in front of it. In this mode, `use_export_folder` is not offered, and
  no result gives a path of the machine.
- A file given as a link is kept for 7 days, and the files share 5 GB, past which a new export is
  refused. `FACETS_PUBLISH_DAYS` and `FACETS_PUBLISH_MAX_GB` change both.

### Changed

- `orderBy`, in `query` and `query_to_file`, takes a list: each entry breaks the ties the ones before it
  leave. **A call that gives a single order outside a list is refused**, and the message says that an
  array is expected.
- In `orderBy`, a target that is neither `dimension` nor `measure` is refused. It used to order by a
  dimension without saying so.
- `refresh_catalog` says that a new column is export only, and that annotating it does not open it.
- The refusal to group by a free text column says which nature allows it.
- `use_connection` no longer offers the system databases of a server.
- The executable contains the ASP.NET Core runtime, and grows from 84 to 112 MB.
- `Microsoft.Data.SqlClient` 7.1.2 and `ModelContextProtocol` 2.4.1.

### Upgrading from 0.3.0

Replace the executable. The dictionary stays as it is.

## [0.3.0] - 2026-11-07

The result of a query can go into a file on the workstation, whole, and each view sets how many rows a
query on it returns to the model.

### Added

- `query_to_file` runs the same request as `query` and writes the whole result to a CSV file on the
  workstation, with no cap on the rows, and a `.json` description beside it. The model receives the
  path, the number of rows and the description, never the rows. Export only columns are accepted as
  dimensions and measures; as a filter, they accept empty and not empty only. The CSV opens in Excel as
  it is: separated by `;`, UTF-8 with a byte order mark, dates in ISO, booleans as 1 or 0, decimals
  with a point. A client that asks for progress notifications receives one every 5,000 rows.
- `use_export_folder` chooses the working folder of the files under the export root of the connection,
  or lists the folders already there.
- Each connection has an export root, asked by `configure add` and changed by the new
  `configure set-export-root`. The default is `%USERPROFILE%\Facets\<label or server>`, outside
  `Documents`, which Windows often synchronises with OneDrive.
- `max_rows` on a view of the dictionary: how many rows a query on it returns to the model, above or
  below the default of the server. The designer sets it under their own login. `describe_view` shows
  it, and a result cut at the cap says that the owner of the dictionary sets it.
- The filter operator `not empty`, wherever `empty` is allowed.

### Changed

- `FACETS_MAX_ROWS` is the default cap of a view that sets none.
- A result cut by the `top` of the request says that the view returns more, up to its cap.

### Upgrading from 0.2.0

Run `Upgrade-0.3.0.sql` once, as an administrator, and replace the executable at the same time. Every
view keeps the default cap until the designer sets one. The procedures of 0.2.0 stay as they are.

## [0.2.0] - 2026-11-07

A column enters the dictionary closed, and only the designer of the database opens it.

### Changed

- A column of a view carries one flag, `is_export_only`, instead of `is_exposed_to_model` and
  `is_sensitive`. An export only column is shown by `describe_view` by its name, with "export only"
  where the others say what they allow, and none of its values; `query` refuses it as a dimension, a
  measure or a filter, and says why. A column the agent must not see at all has no place in the view.
- A column enters the dictionary export only. The designer opens it to queries with an update of
  `facets_dict.columns`, under their own login; the README shows how.
- `annotate_column` takes `exportOnly`, which only closes, and `annotate_view` takes `hide`. The
  procedures refuse the reverse with error 50002, which the agent receives in words.

### Security

- In 0.1.0 the agent could open a hidden or sensitive column, or show a hidden view, through
  `annotate_column` and `annotate_view`. The procedures now close and never open; opening is an update
  of the table, which the login of the server has no right to make.

### Upgrading from 0.1.0

Run `Upgrade-0.2.0.sql` once, as an administrator, then `Create-FacetsDictionaryProcedures.sql`, and
replace the executable at the same time. An open column stays open; a column that was sensitive or
hidden becomes export only.

## [0.1.0] - 2026-11-07

The first release. The agent queries the views of a schema `facets` by aggregating them, and never
writes SQL: it names a view, dimensions, measures and filters, and the server composes the query from
a dictionary.

### Added

- Five scripts in `db/`: the dictionary `facets_dict` and its nine natures, the seven procedures that
  write it, a demo database, the login of the server, and the check of its rights, run as that login.
- The reading tools: `read_domain_note`, `list_views`, `describe_view`, and `query`, which groups,
  folds, filters and orders one view, and returns tab-separated rows capped by the server. Amounts come
  in their unit and to the cent; a week is the ISO week, with its ISO year. A request the server
  refuses names every fault at once.
- The documenting tools, one per procedure: `refresh_catalog`, `annotate_view`, `annotate_column`,
  `annotate_value`, `write_domain_note`, `ask_question`, `answer_question`. Every write records the MCP
  client as its author.
- `use_connection` and `server_info`, and the `configure` command that records the connections in a
  file encrypted for the Windows account. Every result names the database it comes from, and the
  server warns when its login is an administrator.
- A call sent in the same batch as `use_connection` waits for the choice; with no choice under way, it
  answers at once that no database is chosen yet.
